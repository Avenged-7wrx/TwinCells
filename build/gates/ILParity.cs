// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G-PARITY engine (migration design section 3, infra.md 4.3-4.5; M1 B1b). Read-only: works on the text dumps that the
// unchanged build/gates/ILTool.cs writes (types.tsv, methods.tsv, il.txt, meta.tsv) for TwinCells.dll (C) and for the
// parity reference R-opt (build/gates/Build-ParityRef.ps1), plus the build's data files. G-PARITY.ps1 loads it with
// Add-Type; tests/offline/parity/ILParityTests.cs compiles it into the offline test run. Pure functions of the inputs:
// no clock, no file writes, no static mutable state.
//
// Pipeline per part (a folder parts/NN-X present in the build's type-origin.tsv):
//   1. scope: the types whose OUTERMOST declared type has origin parts/NN-X in the respective type-origin.tsv
//      (compiler-made nested types inherit it); R-opt's pack runtime types are never in scope;
//   2. normalisation of names and operands: G-IL's ordinal rule (ILCompare.psm1 Norm, same regexes), anonymous type
//      numbers, the field reference form (MemberRef '::name|:sig' = FieldDef '::name:sig'), <PrivateImplementationDetails>
//      fields by their RVA data hash, branch operands replaced by a label (the targets are kept as instruction indices
//      and compared through the alignment, step 4), local variable indices replaced by '<loc>' (the R->C mapping of the
//      matched instructions must be consistent, step 4), the ldc.i4 slot operand of PatchCounters::Hit and
//      HookHub::Matched replaced by '<slot>' (found by a stack walk back from the call);
//   3. matching: types by name, members by normalised key; a signature map pairs methods whose key M1 changes:
//      (a) COUNTER: C key = R key + a trailing Int32 sub-slot for the multi-target methods of
//      build/patch-methods.tsv (sub '0' rows); (b) parity-sigmap.tsv rows (HELPER and others, R key -> C key);
//      (c) ENTRY: R .ctor(ModInfo) -> C .ctor(). The map is applied to call operands of R bodies too;
//   4. per method: LCS over the normalised instruction texts, hunks = runs of removed (R) and added (C) instructions;
//      matched branches must target matching places (anchors through the alignment), exception regions are paired the
//      same way; method metadata is split into its core, the impl flags (JITP) and the derived part (maxstack, locals,
//      InitLocals: explained only when every body hunk of the method is explained);
//   5. every hunk must be explained by one plumbing class (or a pair of install classes, reported as A+B), each with
//      its operand whitelist (Rules below). A class must own an instruction of the hunk (a hunk of neutral instructions
//      only, such as a changed constant or a removed condition, is never explained); the removal classes must remove
//      their characteristic instruction and the conversions must add their replacement. Two neighbouring hunks that
//      are both unexplained are tried as one (the LCS may split a statement around a shared instruction); an added
//      ModuleId constant that is the first argument of a TwinCells.Platform or HELPER call takes that call's class.
//      Every explained hunk (merged ones as a whole) also passes the structural rules of the M1 B1 review fixes:
//      install balance (HOOK converts each Harmony/native install one to one; TARGET each lookup), the neutral rule (a
//      neutral instruction is an argument of an owned instruction of its side, found by a stack def-use (StackFlow),
//      stands unchanged on the other side, or stores an owned value; only PIN and PROXYV may drop a condition and the
//      jumps of the code they remove; REPORT and ENTRY add no store, pop or branch), branch targets (an added or removed
//      branch stays inside the hunk, goes to the first instruction after it, or pairs with a branch of the other side
//      through the alignment) and ModuleId arguments (a constant equal to the part's id; B2c: a ModuleId in any other
//      position, instance member or constructor of the platform is unexplained until B3 gives it a row). GATE compares the policy
//      constants, REFL keeps reads, writes and invokes apart and the owner type, FIND/NAME match full type names, and
//      HELPER checks each typeof against the parity-sigmap.tsv binding of the run-time Type field it replaces.
//      Structural differences (types or members added or removed, metadata other than JITP/ENTRY/COUNTER/sigmap/
//      derived) and unexplained hunks need a parity-allowlist.txt row, pinned by both hashes; an unexplained hunk is
//      accepted only by a row with class MANUAL and a reviewer note. Explained methods need no row.
//   M1 B1 review round 3 ("fail closed"): no class accepts an instruction by a name pattern any more. Every member, type,
//   string and mapping a class accepts is a reviewed row of build/gates/parity-rules.tsv (with the SRC file:line or the
//   design section that justifies it), and the HookHub API surface is build/hookhub-api.tsv, shared with the parts pass;
//   without both lists (or with a malformed row) the gate fails and nothing is explained. Inside a class an instruction is
//   an ANCHOR (the class's own material: listed pin members, types, 64-hex literals and Alpha2 pin messages; listed
//   verifier types; listed lookups; the install members; the 12 old gate types of infra.md 1.5 through the gate-member map
//   of B2c: exact members with signatures, a gate-policy row per old type, the FaultGate constructor's policy ldsfld and
//   constant owner checked, gate fields retyped FaultGate and removed gate types as GATE structural rows) or SUPPORT (the
//   generic APIs of the same code: File.Exists, string compare, ret/throw, typeof, ...),
//   and support must be tied to an anchor of the same hunk side (TieCheck: an argument or result of one; for PIN and
//   PROXYV also the block a tied condition guards). A store of a Harmony field is HOOK only when the hunk removes the same
//   store; a removed store into a local that kept code reads is no plumbing; REPORT's count is a local, an Int32 field,
//   ldlen or a listed Count/Length getter; REFL's typed member belongs to another part; DERIVED accepts a locals or
//   initlocals change only as the explained hunks make it (a removed local of removed code, a breadcrumb carrier, a listed
//   type change); an exception region is removed only by PIN or PROXYV.
//   M1 B1 review round 4 (second "fail closed" pass): FIND and TRANSITIONAL are exact pairs (find-pair, transitional-pair
//   rows: R member > C member with argument roles; FindType -> TypeIfPresent, never TypeAnyState; cross-part types only);
//   HOOK compares uninstalls by position and a patch designator field by field with the HarmonyMethod it replaces; REFL,
//   ILREAD, CTX, HELPER and TARGET compare the arguments of the converted call by position; NAME takes exact type-name
//   strings; COUNTER needs a patch-methods.tsv row, REPORT a computed count inside a reported transpiler; a comparison keeps
//   its operator; PIN/PROXYV add no jump over kept code and tie conditions only through the stack flow; structural
//   allowlist rows carry only the class that explains them. The LCS split of a converted call's arguments is handled
//   structurally (SplitModuleIds, SplitTrailingArgs, ArgumentHunks), and StackFlow takes the receiver of an external `call`
//   from the call-instance rows (R-opt's MemberRef signatures).
//   M1 B1 review round 6: JITP decodes ILTool's impl text numerically (MethodImplAttributes has no [Flags], so the parts
//   pass's NoInlining|NoOptimization prints "72") and requires exactly R | 0x48; REFL pairs each reflective access with the
//   typed member in its position by name (swapped members fail); TARGET converts a standalone lookup as an install argument
//   does (TargetConversion: kind, name, declaring type and the parameter types in order) and ArgumentHunks attaches the
//   split-off flags/binder of such a lookup to it; ENTRY explains an entry-override method (Initialize) that drops Virtual
//   in an ENTRY type; an unexplained pure removal or addition is tried at its equivalent LCS positions (SlideHunks; M1 B9b:
//   a kept move classifies the other body hunks again under the moved alignment).
//   M1 B1 review round 7: NAME pairs each removed name lookup with the typeof in its position (NamePairs; a merged hunk of
//   two conversions with swapped types is unexplained); TARGET converts a standalone Type.GetEvent into HookHub.Event
//   (target-lookup kind 'event', EventConversion: declaring type and name; the type is typeof or the GameProxy hook type a
//   name-string row names) and accepts the (MethodInfo)/(ConstructorInfo) cast of a target designator (DesignatorCast);
//   PIN and PROXYV remove the `x ?? const` idiom of a value they own (NeutralRule); StackFlow trusts the call-instance rows,
//   matched with the owner's generic arguments dropped (an unlisted external `call` is static), instead of guessing a
//   receiver from an address on the stack.
//   M1 B3a (the parity gaps B3 owns, engineering review): EventConversion reads a name lookup as its type on the R side only;
//   the C side is typeof(T) or R's whole expression, receiver included (G-B3-1, R8-1); REPORT's count is exactly the
//   matching's own count (a local or hoisted local the method writes with a computed value, its array Length or a listed
//   getter of it; no arithmetic, conditional, other field or constant), and an iterator's MoveNext reports for its iterator
//   method (G-B3-2); COUNTER keys the counted method with its signature, so an overload is another method (G-B3-3); the
//   uninstall pairs are unchanged and HookHub keeps their shapes (G-B3-4); Harmony.ReversePatch -> HookHub.ReversePatch is a
//   HOOK pair of kind 'reverse' (ReverseArguments, G-B3-8); a PROXYV removal may add a listed status read (proxyv-added rows,
//   the added anchor, its string argument tied to it; G-B3-10).
//   M1 B3 fixes round 2 (D-M1-08): PIN converts a DCCM framework file pin check to EnvironmentPins.FileMatches("<file>")
//   (pin-file and pin-file-added rows, CheckFilePin: the file of the removed literal, the same branch polarity and place)
//   and refuses a hunk that removes such a literal without moving or converting it; REPORT's count form is syntactic (an
//   index local or a list's Count passes; ReportCountForm states the limit).
//   M1 B9 fixes round 1 (two false accepts that B9b's branch unpairing opened): CheckFilePin refuses a converted check that
//   loses another condition (a removed conditional branch out of the removed code that no removed pin decides: the
//   IsNullOrEmpty guard, checklist K4); KeptBranchPairs requires each pair of kept conditional branches (NeutralRule's
//   pairing) of a class that keeps branches to jump to the same place (BranchTargets compares sets, which a swap passes).
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TwinCells.Gates
{
    // ==================================================================================================================
    // Model
    // ==================================================================================================================
    public sealed class IlInstr
    {
        public int Index, Offset;
        public string Op = "", Operand = "";
        /// <summary>Normalised "op operand"; branch operands are "&lt;L&gt;" (targets in Targets).</summary>
        public string Text = "";
        public int[] Targets;
        /// <summary>Local variable index of ldloc/stloc/ldloca (their Text says "&lt;loc&gt;"; the alignment checks the
        /// mapping), -1 otherwise.</summary>
        public int Local = -1;
        /// <summary>Normalised text with branch targets as instruction indices and locals as V&lt;n&gt; (hashes, report).</summary>
        public string Indexed => Targets != null ? Op + " " + string.Join(",", Targets.Select(t => "#" + t.ToString(CultureInfo.InvariantCulture)))
            : Local >= 0 ? Text.Replace("<loc>", "V" + Local.ToString(CultureInfo.InvariantCulture)) : Text;
    }

    public sealed class IlEh
    {
        public string Kind = "", CatchType = "";
        public int TryStart, TryEnd, HStart, HEnd;
        public string Indexed => "eh " + Kind + " try=#" + TryStart + "..#" + TryEnd + " h=#" + HStart + "..#" + HEnd + (CatchType.Length > 0 ? " " + CatchType : "");
    }

    public sealed class IlMethod
    {
        public string Key = "", Type = "", Name = "", Sig = "";
        public bool NoBody;
        public List<IlInstr> Body = new List<IlInstr>();
        public List<IlEh> Eh = new List<IlEh>();
        public string Meta = "";
        public string Content() => string.Join("\n", Body.Select(i => i.Indexed).Concat(Eh.Select(e => e.Indexed))) + "\n@meta\n" + Meta;

        /// <summary>A method shell for a normalised key "Type::name|sig".</summary>
        public static IlMethod Create(string key)
        {
            var m = new IlMethod { Key = key };
            int c = key.IndexOf("::", StringComparison.Ordinal);
            m.Type = c >= 0 ? key.Substring(0, c) : "";
            var rest = c >= 0 ? key.Substring(c + 2) : key;
            int bar = rest.IndexOf('|');
            m.Name = bar >= 0 ? rest.Substring(0, bar) : rest;
            m.Sig = bar >= 0 ? rest.Substring(bar + 1) : "";
            return m;
        }
    }

    /// <summary>One side (C or R) after normalisation: types, fields, methods (several per key if normalisation joins
    /// them), metadata rows.</summary>
    public sealed class IlSide
    {
        public HashSet<string> Types = new HashSet<string>(StringComparer.Ordinal);
        public Dictionary<string, string> TypeMeta = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, string> Fields = new Dictionary<string, string>(StringComparer.Ordinal); // key -> meta
        public Dictionary<string, List<IlMethod>> Methods = new Dictionary<string, List<IlMethod>>(StringComparer.Ordinal);
        public Dictionary<string, string> Props = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, string> Events = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Reads ILTool dumps given as lines (<PrivateImplementationDetails> fields are normalised by the RVA data
        /// hash that the F rows of the same meta lines give).</summary>
        public static IlSide Read(IEnumerable<string> typesTsv, IEnumerable<string> methodsTsv, IEnumerable<string> ilTxt, IEnumerable<string> metaTsv)
        {
            var s = new IlSide();
            var metaRows = new List<string[]>();
            var rva = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var l in metaTsv)
            {
                if (string.IsNullOrEmpty(l)) continue;
                var c = l.Split(new[] { '\t' }, 3);
                if (c.Length < 3) continue;
                metaRows.Add(c);
                if (c[0] == "F" && c[1].StartsWith("<PrivateImplementationDetails>::", StringComparison.Ordinal))
                {
                    var m = Regex.Match(c[2], @";rva=([^;]*)");
                    if (m.Success) rva[c[1]] = m.Groups[1].Value;
                }
            }
            var norm = new IlNorm(rva);
            foreach (var l in typesTsv) { if (string.IsNullOrEmpty(l)) continue; s.Types.Add(IlNorm.Name(l.Split('\t')[0])); }
            foreach (var c in metaRows)
            {
                string key = norm.Key(c[1]), val = norm.Value(c[2]);
                switch (c[0])
                {
                    case "T": s.TypeMeta[key] = Join(s.TypeMeta, key, val); break;
                    case "F": s.Fields[key] = Join(s.Fields, key, val); break;
                    case "P": s.Props[key] = Join(s.Props, key, val); break;
                    case "E": s.Events[key] = Join(s.Events, key, val); break;
                }
            }
            var methodMeta = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
            foreach (var c in metaRows)
                if (c[0] == "M")
                {
                    var k = norm.Key(c[1]);
                    if (!methodMeta.TryGetValue(k, out var q)) methodMeta[k] = q = new Queue<string>();
                    q.Enqueue(norm.Value(c[2]));
                }
            IlMethod cur = null;
            var raw = new List<string>();
            void Flush()
            {
                if (cur == null) return;
                IlParse.Body(cur, raw, norm);
                Add(s, cur, methodMeta);
                cur = null; raw.Clear();
            }
            foreach (var l in ilTxt)
            {
                if (l == null) continue;
                if (l.StartsWith("== ", StringComparison.Ordinal))
                {
                    Flush();
                    var hdr = l.Substring(3); int at = hdr.LastIndexOf("  il=", StringComparison.Ordinal);
                    if (at >= 0) hdr = hdr.Substring(0, at);
                    cur = NewMethod(norm.Key(hdr));
                }
                else if (cur != null && l.Trim().Length > 0) raw.Add(l.Trim());
            }
            Flush();
            foreach (var l in methodsTsv)
            {
                if (string.IsNullOrEmpty(l)) continue;
                var c = l.Split('\t');
                if (c.Length >= 6 && c[0] == "M" && c[5] == "nobody")
                {
                    var m = NewMethod(norm.Key(c[1] + "::" + c[2])); m.NoBody = true;
                    Add(s, m, methodMeta);
                }
                else if (c.Length >= 3 && c[0] == "F")
                {
                    var k = norm.Key(c[1] + "::" + c[2]);
                    if (!s.Fields.ContainsKey(k)) s.Fields[k] = "";
                }
            }
            return s;
        }

        static string Join(Dictionary<string, string> d, string k, string v) => d.TryGetValue(k, out var old) ? old + "\n#\n" + v : v;

        static IlMethod NewMethod(string key) => IlMethod.Create(key);

        static void Add(IlSide s, IlMethod m, Dictionary<string, Queue<string>> meta)
        {
            if (meta.TryGetValue(m.Key, out var q) && q.Count > 0) m.Meta = q.Dequeue();
            if (!s.Methods.TryGetValue(m.Key, out var list)) s.Methods[m.Key] = list = new List<IlMethod>();
            list.Add(m);
        }

        public static string TypeOfKey(string key) { int c = key.IndexOf("::", StringComparison.Ordinal); return c < 0 ? key : key.Substring(0, c); }
    }

    // ==================================================================================================================
    // Normalisation
    // ==================================================================================================================
    public sealed class IlNorm
    {
        // ILCompare.psm1 Norm (G-IL), same patterns in the same order.
        static readonly Regex[] OrdinalRx =
        {
            new Regex(@"DisplayClass\d+_(\d+)", RegexOptions.CultureInvariant),
            new Regex(@"(<[^<>]*>b__)\d+_(\d+)", RegexOptions.CultureInvariant),
            new Regex(@"<>9__\d+_(\d+)", RegexOptions.CultureInvariant),
            new Regex(@"(<[^<>]*>d__)\d+", RegexOptions.CultureInvariant),
            new Regex(@"<>o__\d+", RegexOptions.CultureInvariant),
            new Regex(@"(>g__[^|<>]*)\|\d+_(\d+)", RegexOptions.CultureInvariant),
            new Regex(@"<>O(::|/)<\d+>__", RegexOptions.CultureInvariant),
        };
        static readonly string[] OrdinalTo = { "DisplayClass#_$1", "${1}#_${2}", "<>9__#_$1", "${1}#", "<>o__#", "${1}|#_${2}", "<>O${1}<#>__" };
        static readonly Regex AnonRx = new Regex(@"<>f__AnonymousType\d+", RegexOptions.CultureInvariant);
        static readonly Regex PidRx = new Regex(@"<PrivateImplementationDetails>::([^:|\s]+)(\|?:)([^\s,]*)", RegexOptions.CultureInvariant);
        readonly IDictionary<string, string> rva;
        readonly IDictionary<string, string> operandMap;

        public IlNorm(IDictionary<string, string> rvaOf, IDictionary<string, string> operandMap = null) { rva = rvaOf ?? new Dictionary<string, string>(); this.operandMap = operandMap; }

        /// <summary>Type names and member keys: G-IL ordinals and anonymous type numbers.</summary>
        public static string Name(string s)
        {
            for (int i = 0; i < OrdinalRx.Length; i++) s = OrdinalRx[i].Replace(s, OrdinalTo[i]);
            return AnonRx.Replace(s, "<>f__AnonymousType#");
        }
        public string Key(string s) => Pid(Name(s));
        public string Value(string s) => Pid(Name(s)).Replace("|:", ":");
        /// <summary>An instruction operand: names, field reference form, <PrivateImplementationDetails> data, map.</summary>
        public string Operand(string s)
        {
            s = Pid(Name(s)).Replace("|:", ":");
            if (operandMap != null && operandMap.TryGetValue(s, out var mapped)) s = mapped;
            return s;
        }
        string Pid(string s)
        {
            if (s.IndexOf("<PrivateImplementationDetails>::", StringComparison.Ordinal) < 0) return s;
            return PidRx.Replace(s, m =>
            {
                var raw = "<PrivateImplementationDetails>::" + m.Groups[1].Value + ":" + m.Groups[3].Value;
                return rva.TryGetValue(raw, out var r) ? "<PrivateImplementationDetails>::{data " + r + "}:" + m.Groups[3].Value : m.Value.Replace("|:", ":");
            });
        }
    }

    public static class IlParse
    {
        static readonly Dictionary<string, OpCode> Ops = new Dictionary<string, OpCode>(StringComparer.Ordinal);
        static IlParse()
        {
            foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            { var op = (OpCode)f.GetValue(null); Ops[op.Name] = op; }
        }
        public static bool Known(string op) => Ops.ContainsKey(op);
        public static bool IsBranch(string op) => Ops.TryGetValue(op, out var o) && (o.OperandType == OperandType.InlineBrTarget || o.OperandType == OperandType.ShortInlineBrTarget || o.OperandType == OperandType.InlineSwitch);
        /// <summary>M1 B5b: the long form of a short branch opcode ("brfalse.s" -> "brfalse"); any other opcode unchanged.</summary>
        public static string LongBranch(string op) => op.EndsWith(".s", StringComparison.Ordinal) && Ops.TryGetValue(op, out var o) && o.OperandType == OperandType.ShortInlineBrTarget ? op.Substring(0, op.Length - 2) : op;
        /// <summary>The opcode's flow control (Next for an unknown opcode).</summary>
        public static FlowControl Flow(string op) => Ops.TryGetValue(op, out var o) ? o.FlowControl : FlowControl.Next;
        static readonly Regex LocalRx = new Regex(@"^(ldloca|ldloc|stloc)(\.s|\.([0-3]))?$", RegexOptions.CultureInvariant);
        static readonly Regex InstrRx = new Regex(@"^IL_([0-9a-f]{4,}): (\S+)(?: (.*))?$", RegexOptions.CultureInvariant);
        static readonly Regex EhRx = new Regex(@"^eh (\S+) try=(\d+)\+(\d+) h=(\d+)\+(\d+)(?: (.*))?$", RegexOptions.CultureInvariant);

        /// <summary>Parses ILTool body lines ("IL_xxxx: op operand", "eh Kind try=o+l h=o+l [type]") into a method.</summary>
        public static void Body(IlMethod m, IList<string> lines, IlNorm norm)
        {
            var raws = new List<(int off, string op, string operand)>();
            var ehs = new List<Match>();
            foreach (var l in lines)
            {
                var mi = InstrRx.Match(l);
                if (mi.Success) { raws.Add((int.Parse(mi.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture), mi.Groups[2].Value, mi.Groups[3].Success ? mi.Groups[3].Value : "")); continue; }
                var me = EhRx.Match(l);
                if (me.Success) { ehs.Add(me); continue; }
                throw new FormatException("ILParity: unreadable IL line in " + m.Key + ": " + l);
            }
            var byOffset = new Dictionary<int, int>();
            for (int i = 0; i < raws.Count; i++) byOffset[raws[i].off] = i;
            int IndexAt(int off)
            {
                if (byOffset.TryGetValue(off, out var i)) return i;
                for (int k = 0; k < raws.Count; k++) if (raws[k].off >= off) return k;
                return raws.Count;
            }
            m.Body.Clear();
            for (int i = 0; i < raws.Count; i++)
            {
                var (off, op, operand) = raws[i];
                var x = new IlInstr { Index = i, Offset = off, Op = op };
                if (IsBranch(op))
                {
                    var t = operand.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => IndexAt(int.Parse(s.Trim().Substring(3), NumberStyles.HexNumber, CultureInfo.InvariantCulture))).ToArray();
                    x.Targets = t; x.Operand = string.Join(",", t.Select(_ => "<L>"));
                }
                else if (LocalRx.IsMatch(op))
                {
                    var lm = LocalRx.Match(op);
                    x.Local = lm.Groups[3].Success ? int.Parse(lm.Groups[3].Value, CultureInfo.InvariantCulture) : int.Parse(operand, CultureInfo.InvariantCulture);
                    x.Operand = "<loc>"; x.Text = lm.Groups[1].Value + " <loc>"; m.Body.Add(x); continue;
                }
                else x.Operand = norm == null ? operand : norm.Operand(operand);
                // M1 B5b (false reject found by part 03, CoopDiagHooks.AfterFrame: code added inside a branch's span turns the
                // compiler's `brfalse.s` into `brfalse`): a branch's short and long encodings are the same instruction for the
                // alignment (Text); Op and Indexed (hashes, report) keep the encoding, and a matched branch must still target
                // the matching place (IlDiff.Diff)
                x.Text = (x.Targets != null ? LongBranch(op) : op) + (x.Operand.Length > 0 ? " " + x.Operand : "");
                m.Body.Add(x);
            }
            m.Eh.Clear();
            foreach (var e in ehs)
            {
                int to = int.Parse(e.Groups[2].Value, CultureInfo.InvariantCulture), tl = int.Parse(e.Groups[3].Value, CultureInfo.InvariantCulture);
                int ho = int.Parse(e.Groups[4].Value, CultureInfo.InvariantCulture), hl = int.Parse(e.Groups[5].Value, CultureInfo.InvariantCulture);
                m.Eh.Add(new IlEh
                {
                    Kind = e.Groups[1].Value, CatchType = e.Groups[6].Success ? (norm == null ? e.Groups[6].Value : norm.Operand(e.Groups[6].Value)) : "",
                    TryStart = IndexAt(to), TryEnd = IndexAt(to + tl), HStart = IndexAt(ho), HEnd = IndexAt(ho + hl),
                });
            }
            Slots(m);
        }

        public const string HitPrefix = "call TwinCells.Platform.PatchCounters::Hit|Void(Int32";
        public const string MatchedCall = "call TwinCells.Platform.HookHub::Matched|Void(Int32,Int32)";
        /// <summary>M1 B7a (gap G3-P-4): the report of a transpiler with a build/transpilers.tsv row per target,
        /// Matched(first slot, n, __originalMethod) (build/lib/PartsPass.cs item 5).</summary>
        public const string MatchedCall3 = "call TwinCells.Platform.HookHub::Matched|Void(Int32,Int32,System.Reflection.MethodBase)";
        public static bool IsMatchedCall(string text) => text == MatchedCall || text == MatchedCall3;

        /// <summary>Slot placeholder (design section 3, "Normalisation"): the ldc.i4 that pushes the slot argument of
        /// PatchCounters::Hit and HookHub::Matched becomes "ldc.i4 &lt;slot&gt;".</summary>
        static void Slots(IlMethod m)
        {
            StackFlow flow = null;
            for (int i = 0; i < m.Body.Count; i++)
            {
                var x = m.Body[i];
                bool hit = x.Text.StartsWith(HitPrefix, StringComparison.Ordinal);
                bool matched = IsMatchedCall(x.Text);
                if (!hit && !matched) continue;
                int args = ParamCount(x.Operand);
                // review round 4 (finding "FirstArgPusher counts no receiver for a plain call"): the stack flow finds the
                // slot argument (both callees are static); the backward walk is the fallback when the flow is not followed
                flow = flow ?? StackFlow.Of(m);
                int p = -1;
                if (flow.Ok && i < flow.Popped.Length && flow.Popped[i].Count == args && flow.Popped[i][0].Count == 1) p = flow.Popped[i][0].First();
                if (p < 0) p = FirstArgPusher(m.Body, i, args);
                if (p < 0 && hit) p = i - args;          // Hit's arguments are constants and ldarg/ldnull: positional
                if (p >= 0 && p < i && LdcValue(m.Body[p]).HasValue) { m.Body[p].Text = "ldc.i4 <slot>"; m.Body[p].Operand = "<slot>"; }
            }
        }

        /// <summary>Walks back from the call at index i to the instruction that pushed its first of `args` arguments,
        /// using the opcode stack behaviour (calls: their printed signature; `call` is taken as static, a `.ctor` call
        /// as instance). -1 when the walk meets a branch target, a branch or an unknown stack effect.</summary>
        public static int FirstArgPusher(IList<IlInstr> body, int i, int args)
        {
            var targets = new HashSet<int>(body.Where(b => b.Targets != null).SelectMany(b => b.Targets));
            int need = args;
            for (int k = i - 1; k >= 0; k--)
            {
                var x = body[k];
                if (x.Targets != null) return -1;
                if (!StackEffect(x, out int pop, out int push)) return -1;
                need = need - push + pop;
                if (need <= 0) return need == 0 ? k : -1;
                if (targets.Contains(k)) return -1;
            }
            return -1;
        }

        public static bool StackEffect(IlInstr x, out int pop, out int push)
        {
            pop = push = 0;
            if (!Ops.TryGetValue(x.Op, out var o)) return false;
            switch (o.StackBehaviourPush)
            {
                case StackBehaviour.Push0: push = 0; break;
                case StackBehaviour.Push1_push1: push = 2; break;
                case StackBehaviour.Varpush: push = ReturnsVoid(x.Operand) ? 0 : 1; break;
                default: push = 1; break;
            }
            switch (o.StackBehaviourPop)
            {
                case StackBehaviour.Pop0: pop = 0; break;
                case StackBehaviour.Pop1: case StackBehaviour.Popi: case StackBehaviour.Popref: pop = 1; break;
                case StackBehaviour.Pop1_pop1: case StackBehaviour.Popi_pop1: case StackBehaviour.Popi_popi: case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4: case StackBehaviour.Popi_popr8: case StackBehaviour.Popref_pop1: case StackBehaviour.Popref_popi: pop = 2; break;
                case StackBehaviour.Popi_popi_popi: case StackBehaviour.Popref_popi_popi: case StackBehaviour.Popref_popi_popi8: case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8: case StackBehaviour.Popref_popi_popref: case StackBehaviour.Popref_popi_pop1: pop = 3; break;
                case StackBehaviour.Varpop:
                    if (x.Op == "ret") return false;
                    if (x.Op == "newobj") { pop = ParamCount(x.Operand); push = 1; }
                    else pop = ParamCount(x.Operand) + (x.Op == "callvirt" || MemberName(x.Operand) == ".ctor" ? 1 : 0);
                    if (x.Op == "calli") return false;
                    break;
                default: return false;
            }
            return true;
        }

        public static long? LdcValue(IlInstr x)
        {
            switch (x.Op)
            {
                case "ldc.i4.m1": return -1;
                case "ldc.i4.0": return 0; case "ldc.i4.1": return 1; case "ldc.i4.2": return 2; case "ldc.i4.3": return 3;
                case "ldc.i4.4": return 4; case "ldc.i4.5": return 5; case "ldc.i4.6": return 6; case "ldc.i4.7": return 7; case "ldc.i4.8": return 8;
                case "ldc.i4": case "ldc.i4.s":
                    if (x.Operand == "<slot>") return 0;
                    return long.TryParse(x.Operand, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;
            }
            return null;
        }

        /// <summary>Owner::name|Ret(P1,P2)[`N][&lt;...&gt;] -> number of parameters.</summary>
        public static int ParamCount(string operand)
        {
            var sig = SigOf(operand); if (sig == null) return 0;
            int open = sig.IndexOf('('); if (open < 0) return 0;
            int depth = 0, count = 0; bool any = false;
            for (int i = open + 1; i < sig.Length; i++)
            {
                char ch = sig[i];
                if (ch == '<' || ch == '[' || ch == '(') depth++;
                else if (ch == '>' || ch == ']') depth--;
                else if (ch == ')') { if (depth == 0) break; depth--; }
                else if (ch == ',' && depth == 0) count++;
                if (!char.IsWhiteSpace(ch) && ch != ')') any = true;
            }
            return any ? count + 1 : 0;
        }
        /// <summary>Owner::name|Ret(P1,P2) -> ["P1", "P2"] (top-level commas only).</summary>
        public static List<string> ParamTypes(string operand)
        {
            var list = new List<string>();
            var sig = SigOf(operand); if (sig == null) return list;
            int open = sig.IndexOf('('); if (open < 0) return list;
            int depth = 0; var cur = new StringBuilder();
            for (int i = open + 1; i < sig.Length; i++)
            {
                char ch = sig[i];
                if (ch == ')' && depth == 0) break;
                if (ch == '<' || ch == '[' || ch == '(') depth++;
                else if (ch == '>' || ch == ']' || ch == ')') depth--;
                if (ch == ',' && depth == 0) { list.Add(cur.ToString()); cur.Clear(); continue; }
                cur.Append(ch);
            }
            if (cur.Length > 0 || list.Count > 0) list.Add(cur.ToString());
            return list;
        }
        public static bool ReturnsVoid(string operand) { var s = SigOf(operand); return s != null && s.StartsWith("Void(", StringComparison.Ordinal); }
        static string SigOf(string operand)
        {
            int c = operand.IndexOf("::", StringComparison.Ordinal); if (c < 0) return null;
            // M1 B7a (gap G-B7-1, round-8 finding R8-3): a compiler-made local-function name carries a pipe of its own
            // ("ComboFixPatch::<Install>g__Patch|9_0|Void(..)"); the signature follows the last pipe before the parameter
            // list, so ReturnsVoid, ParamCount and ParamTypes read "Void(..)" and not "9_0|Void(..)"
            int open = operand.IndexOf('(', c);
            int bar = open < 0 ? operand.IndexOf('|', c) : operand.LastIndexOf('|', open);
            return bar < c ? null : operand.Substring(bar + 1);
        }
        public static string MemberName(string operand)
        {
            int c = operand.IndexOf("::", StringComparison.Ordinal); if (c < 0) return "";
            var rest = operand.Substring(c + 2);
            int e = rest.IndexOfAny(new[] { '|', ':' });
            return e < 0 ? rest : rest.Substring(0, e);
        }
        public static string Owner(string operand) { int c = operand.IndexOf("::", StringComparison.Ordinal); return c < 0 ? "" : operand.Substring(0, c); }
        public static string LdstrValue(IlInstr x) => x.Op == "ldstr" && x.Operand.Length >= 2 ? x.Operand.Substring(1, x.Operand.Length - 2) : null;
    }

    // ==================================================================================================================
    // Diff
    // ==================================================================================================================
    public sealed class Hunk
    {
        /// <summary>body | branch | eh-removed | eh-added | eh-changed</summary>
        public string Kind = "body";
        public int RStart, REnd, CStart, CEnd;
        public List<IlInstr> Removed = new List<IlInstr>(), Added = new List<IlInstr>();
        public IlEh REh, CEh;
        public string Class, Why;
        public override string ToString()
        {
            var sb = new StringBuilder();
            sb.Append(Kind).Append(" R[").Append(RStart).Append("..").Append(REnd).Append(") C[").Append(CStart).Append("..").Append(CEnd).Append(")");
            if (REh != null) sb.Append(" R ").Append(REh.Indexed);
            if (CEh != null) sb.Append(" C ").Append(CEh.Indexed);
            foreach (var x in Removed) sb.Append("\n      - ").Append(x.Indexed);
            foreach (var x in Added) sb.Append("\n      + ").Append(x.Indexed);
            return sb.ToString();
        }
    }

    public sealed class MethodDiff
    {
        public List<Hunk> Hunks = new List<Hunk>();
        public int[] MapR, MapC;
        /// <summary>Local variable mapping R -> C and C -> R taken from the matched instructions.</summary>
        public Dictionary<int, int> LocalR2C = new Dictionary<int, int>(), LocalC2R = new Dictionary<int, int>();
        /// <summary>M1 B5b: the latest-match alignment was taken (the earliest one used the locals inconsistently).</summary>
        public bool LateAlignment;
        /// <summary>M1 B9b (gap G3-B9-1): matched conditional branch pairs that targeted different places and were left
        /// unmatched (IlDiff.Diff).</summary>
        public int UnpairedBranches;
        /// <summary>M1 B9b (gap G6-P-8): unmatched conditional branch pairs of one gap (same text, same anchored target)
        /// matched again after the unpairing (IlDiff.Diff).</summary>
        public int RepairedBranches;
        /// <summary>M1 B9b (G3-B9-1, verifier case rc3-fm-ds-full2): moves of SlideHunks kept, and those refused because a
        /// hunk explained before was no longer explained under the moved alignment.</summary>
        public int Slides, SlidesRefused;
    }

    public static class IlDiff
    {
        public const long MaxCells = 9_000_000;

        public static MethodDiff Diff(IlMethod r, IlMethod c)
        {
            var a = r.Body; var b = c.Body;
            int n = a.Count, m = b.Count;
            var d = new MethodDiff { MapR = Enumerable.Repeat(-1, n).ToArray(), MapC = Enumerable.Repeat(-1, m).ToArray() };
            int pre = 0; while (pre < n && pre < m && a[pre].Text == b[pre].Text) { d.MapR[pre] = pre; d.MapC[pre] = pre; pre++; }
            int suf = 0; while (suf < n - pre && suf < m - pre && a[n - 1 - suf].Text == b[m - 1 - suf].Text) { d.MapR[n - 1 - suf] = m - 1 - suf; d.MapC[m - 1 - suf] = n - 1 - suf; suf++; }
            int rn = n - pre - suf, cm = m - pre - suf;
            if (rn > 0 && cm > 0 && (long)rn * cm <= MaxCells)
            {
                var L = new int[rn + 1, cm + 1];
                for (int i = rn - 1; i >= 0; i--)
                    for (int j = cm - 1; j >= 0; j--)
                        L[i, j] = a[pre + i].Text == b[pre + j].Text ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
                int x = 0, y = 0;
                while (x < rn && y < cm)
                {
                    if (a[pre + x].Text == b[pre + y].Text) { d.MapR[pre + x] = pre + y; d.MapC[pre + y] = pre + x; x++; y++; }
                    else if (L[x + 1, y] >= L[x, y + 1]) x++;
                    else y++;
                }
                // M1 B5b (false reject found by part 05, DownedAnchorPatch.Install): the alignment above matches an equal pair as
                // early as possible. When a deleted statement begins like the kept statement after it (SRC's pin check
                // `var original=typeof(ModEntry).Assembly; ...` before `var mod=typeof(ModEntry);`), the kept `ldtoken; call
                // GetTypeFromHandle; stloc` pairs with the deleted one's, so the matched loads of the kept local disagree with
                // the matched store ("locals" hunks, unexplainable). Only then the alignment of the same length that matches as
                // late as possible is tried, and it is taken when its matched locals are consistent. A method whose early
                // alignment is consistent keeps it, so no other result changes; the later alignment is an LCS as well, and
                // every hunk it leaves is classified by the same rules.
            }
            // The matched prefix above is itself an earliest match and can run into the deleted statement (its first
            // `ldtoken; call GetTypeFromHandle` equal to the kept statement's), so the late alignment starts at the last
            // statement boundary of the prefix (StatementStart: no value on the stack; the instructions before it are equal on
            // both sides) and keeps the prefix before it and the matched suffix (a latest match).
            if ((rn > 0 || cm > 0) && !LocalsConsistent(a, b, d.MapR))
            {
                int p0 = StatementStart(r, pre);
                int ln = n - suf - p0, lm = m - suf - p0;
                if (ln >= 0 && lm >= 0 && (long)ln * lm <= MaxCells)
                {
                    var lateR = Enumerable.Repeat(-1, n).ToArray(); var lateC = Enumerable.Repeat(-1, m).ToArray();
                    for (int k = 0; k < p0; k++) { lateR[k] = k; lateC[k] = k; }
                    for (int k = 0; k < suf; k++) { lateR[n - 1 - k] = m - 1 - k; lateC[m - 1 - k] = n - 1 - k; }
                    var F = new int[ln + 1, lm + 1];
                    for (int i = 1; i <= ln; i++)
                        for (int j = 1; j <= lm; j++)
                            F[i, j] = a[p0 + i - 1].Text == b[p0 + j - 1].Text ? F[i - 1, j - 1] + 1 : Math.Max(F[i - 1, j], F[i, j - 1]);
                    int u = ln, v = lm;
                    while (u > 0 && v > 0)
                    {
                        if (a[p0 + u - 1].Text == b[p0 + v - 1].Text) { lateR[p0 + u - 1] = p0 + v - 1; lateC[p0 + v - 1] = p0 + u - 1; u--; v--; }
                        else if (F[u - 1, v] >= F[u, v - 1]) u--;
                        else v--;
                    }
                    int early = d.MapR.Count(x => x >= 0);
                    if (p0 + F[ln, lm] + suf == early && LocalsConsistent(a, b, lateR)) { d.MapR = lateR; d.MapC = lateC; d.LateAlignment = true; }
                }
            }
            // M1 B9b (gap G3-B9-1, B3 round-3 finding R3-F1: G-PARITY rejected the realistic part-25 port of DeathSoundPatch::Bind):
            // the LCS may pair a conditional branch of deleted code with an added conditional branch of the same text (the
            // deleted base check's `||` brtrue with the brtrue on EnvironmentPins.FileMatches that converts the next pin check),
            // and a matched branch whose target anchors to another place was a "branch" hunk no class may explain, before PIN
            // and CheckFilePin saw the conversion. Such a pair of conditional branches (one target each) is no match: both are
            // left unmatched, so each joins the body hunk(s) around it and the classes judge it there (BranchTargets: an added
            // branch that leaves its hunk must go where a removed branch of the hunk went, and the reverse; CheckFilePin: the
            // FileMatches branch pairs with the removed comparison's branch, same polarity and place). Repeated until no such
            // pair is left (an unmatched instruction moves the anchors). A kept branch whose target really moved stays
            // unexplained: alone it makes a hunk of neutral instructions only; inside the hunk of a class that keeps each branch
            // KeptBranchPairs refuses it (M1 B9 fixes round 1: BranchTargets compares sets of places, which two swapped targets
            // pass); a removal class adds a jump only inside its hunk (BranchTargets), and a converted DCCM file pin check
            // keeps every other condition (CheckFilePin, checklist K4).
            // Unconditional branches (br, leave) and switch keep the "branch" hunk below.
            // The second step re-pairs, inside one gap between two matched instructions, an unmatched conditional branch of R
            // with an unmatched one of C of the same text whose targets anchor to the same place (in order, so the alignment
            // stays monotone): the pair the LCS missed when it took the wrong partner (part 09's ChainCache.cs:133, gap G6-P-8:
            // SRC's kept IsNullOrEmpty brtrue had been paired with the brtrue on FileMatches, so the guard's own brtrue of C was
            // left over). A re-paired branch is exactly what the LCS and the branch check below accept (same text, same anchored
            // target); a pair is tried once, and the two steps repeat until nothing changes.
            var tried = new HashSet<long>();
            for (bool moved = true; moved;)
            {
                moved = false;
                for (int i = 0; i < n; i++)
                {
                    int j = d.MapR[i];
                    if (j < 0 || a[i].Targets == null || a[i].Targets.Length != 1 || b[j].Targets == null || b[j].Targets.Length != 1) continue;
                    if (IlParse.Flow(a[i].Op) != FlowControl.Cond_Branch || IlParse.Flow(b[j].Op) != FlowControl.Cond_Branch) continue;
                    if (AnchorR(d, a[i].Targets[0], n, m) == AnchorC(d, b[j].Targets[0], m)) continue;
                    d.MapR[i] = -1; d.MapC[j] = -1; d.UnpairedBranches++; moved = true;
                }
                if (d.UnpairedBranches == 0) break;
                // the gaps: runs of unmatched R instructions [i0, i1) and C instructions [j0, j1) between the same matched pairs
                int ri0 = 0, ci0 = 0;
                while (ri0 < n || ci0 < m)
                {
                    if (ri0 < n && ci0 < m && d.MapR[ri0] == ci0) { ri0++; ci0++; continue; }
                    int ri1 = ri0, ci1 = ci0;
                    while (ri1 < n && d.MapR[ri1] < 0) ri1++;
                    while (ci1 < m && d.MapC[ci1] < 0) ci1++;
                    int next = ci0;
                    for (int i = ri0; i < ri1; i++)
                    {
                        if (a[i].Targets == null || a[i].Targets.Length != 1 || IlParse.Flow(a[i].Op) != FlowControl.Cond_Branch) continue;
                        for (int j = next; j < ci1; j++)
                        {
                            if (b[j].Text != a[i].Text || b[j].Targets == null || b[j].Targets.Length != 1 || !tried.Add(((long)i << 32) | (uint)j)) continue;
                            d.MapR[i] = j; d.MapC[j] = i;
                            if (AnchorR(d, a[i].Targets[0], n, m) == AnchorC(d, b[j].Targets[0], m)) { next = j + 1; d.RepairedBranches++; moved = true; break; }
                            d.MapR[i] = -1; d.MapC[j] = -1;
                        }
                    }
                    if (ri1 == ri0 && ci1 == ci0) { ri0++; ci0++; } else { ri0 = ri1; ci0 = ci1; }
                }
            }
            // hunks: maximal runs of unmatched instructions between matched pairs
            int ri = 0, ci = 0;
            while (ri < n || ci < m)
            {
                if (ri < n && ci < m && d.MapR[ri] == ci) { ri++; ci++; continue; }
                var h = new Hunk { RStart = ri, CStart = ci };
                while (ri < n && d.MapR[ri] < 0) h.Removed.Add(a[ri++]);
                while (ci < m && d.MapC[ci] < 0) h.Added.Add(b[ci++]);
                h.REnd = ri; h.CEnd = ci;
                if (h.Removed.Count == 0 && h.Added.Count == 0) { ri++; ci++; continue; } // (cannot happen)
                d.Hunks.Add(h);
            }
            // matched branches must target matching places
            for (int i = 0; i < n; i++)
            {
                int j = d.MapR[i]; if (j < 0 || a[i].Targets == null) continue;
                var ta = a[i].Targets; var tb = b[j].Targets;
                bool ok = tb != null && ta.Length == tb.Length;
                for (int k = 0; ok && k < ta.Length; k++) ok = AnchorR(d, ta[k], n, m) == AnchorC(d, tb[k], m);
                if (!ok) d.Hunks.Add(new Hunk { Kind = "branch", RStart = i, REnd = i + 1, CStart = j, CEnd = j + 1, Removed = { a[i] }, Added = { b[j] } });
            }
            // matched instructions must use the locals consistently (a renumbering is fine, a swap of uses is not)
            var r2c = d.LocalR2C; var c2r = d.LocalC2R;
            for (int i = 0; i < n; i++)
            {
                int j = d.MapR[i]; if (j < 0 || a[i].Local < 0) continue;
                int lr = a[i].Local, lc = b[j].Local;
                bool ok = lc >= 0 && (!r2c.TryGetValue(lr, out var x1) || x1 == lc) && (!c2r.TryGetValue(lc, out var y1) || y1 == lr);
                if (ok) { r2c[lr] = lc; c2r[lc] = lr; }
                else d.Hunks.Add(new Hunk { Kind = "locals", RStart = i, REnd = i + 1, CStart = j, CEnd = j + 1, Removed = { a[i] }, Added = { b[j] } });
            }
            // exception regions: pair by kind, type and anchored bounds
            var used = new bool[c.Eh.Count];
            foreach (var er in r.Eh)
            {
                int hit = -1;
                for (int k = 0; k < c.Eh.Count && hit < 0; k++)
                {
                    if (used[k]) continue; var ec = c.Eh[k];
                    if (er.Kind == ec.Kind && er.CatchType == ec.CatchType && AnchorR(d, er.TryStart, n, m) == AnchorC(d, ec.TryStart, m) && AnchorR(d, er.TryEnd, n, m) == AnchorC(d, ec.TryEnd, m) &&
                        AnchorR(d, er.HStart, n, m) == AnchorC(d, ec.HStart, m) && AnchorR(d, er.HEnd, n, m) == AnchorC(d, ec.HEnd, m)) hit = k;
                }
                if (hit >= 0) used[hit] = true;
                else d.Hunks.Add(new Hunk { Kind = "eh-removed", RStart = er.TryStart, REnd = er.HEnd, CStart = -1, CEnd = -1, REh = er });
            }
            for (int k = 0; k < c.Eh.Count; k++)
                if (!used[k]) d.Hunks.Add(new Hunk { Kind = "eh-added", RStart = -1, REnd = -1, CStart = c.Eh[k].TryStart, CEnd = c.Eh[k].HEnd, CEh = c.Eh[k] });
            return d;
        }

        /// <summary>M1 B5b: the largest index p &lt;= pre before which every pushed value is consumed (no consumer of
        /// instructions 0..p-1 lies at or after p): the last statement boundary of R's matched prefix (the prefix is the same
        /// on both sides). 0 when the stack flow is not followed.</summary>
        public static int StatementStart(IlMethod r, int pre)
        {
            if (pre <= 0) return 0;
            var f = StackFlow.Of(r);
            if (!f.Ok) return 0;
            for (int p = pre; p > 0; p--)
            {
                bool open = false;
                for (int i = 0; i < p && !open; i++)
                    foreach (var k in f.Consumers[i]) if (k >= p) { open = true; break; }
                if (!open) return p;
            }
            return 0;
        }

        /// <summary>M1 B5b: the matched instructions use the locals consistently (the same test as the "locals" hunks below).</summary>
        static bool LocalsConsistent(IList<IlInstr> a, IList<IlInstr> b, int[] mapR)
        {
            var r2c = new Dictionary<int, int>(); var c2r = new Dictionary<int, int>();
            for (int i = 0; i < a.Count; i++)
            {
                int j = mapR[i]; if (j < 0 || a[i].Local < 0) continue;
                int lr = a[i].Local, lc = b[j].Local;
                if (lc < 0 || (r2c.TryGetValue(lr, out var x1) && x1 != lc) || (c2r.TryGetValue(lc, out var y1) && y1 != lr)) return false;
                r2c[lr] = lc; c2r[lc] = lr;
            }
            return true;
        }

        /// <summary>The C index of the first matched R instruction at or after t (C count when none).</summary>
        public static int AnchorR(MethodDiff d, int t, int n, int m) { for (int i = t; i < n; i++) if (d.MapR[i] >= 0) return d.MapR[i]; return m; }
        public static int AnchorC(MethodDiff d, int t, int m) { for (int j = t; j < m; j++) if (d.MapC[j] >= 0) return j; return m; }
    }

    /// <summary>Def-use of evaluation-stack values in one method body (B1 fix of the review findings on neutral
    /// instructions): a forward data-flow over the instruction graph (branch targets, fall-through, exception handlers;
    /// a catch or filter handler starts with the exception object, producer -2) that records, for every instruction,
    /// which instructions pop the values it pushes and which producers the values it pops have. Ok is false when the
    /// analysis cannot follow the body (unknown stack effect such as calli, a stack underflow or two paths that meet with
    /// different stack depths); callers then treat every neutral instruction as not consumed (conservative). ILTool's
    /// operand does not say whether a plain `call` has `this` (CallIsInstance decides); a wrong guess leaves a value
    /// unattributed or makes two paths disagree, which again only makes the rules stricter.</summary>
    public sealed class StackFlow
    {
        public bool Ok = true;
        /// <summary>Per instruction: the instructions that pop a value it pushed.</summary>
        public HashSet<int>[] Consumers;
        /// <summary>Per instruction: the producer sets of the values it pops, deepest first.</summary>
        public List<HashSet<int>>[] Popped;
        /// <summary>Per instruction: how many values it pushes (-1 = never reached).</summary>
        public int[] Pushes;

        static readonly HashSet<string> TypeStatics = new HashSet<string>(StringComparer.Ordinal)
            { "GetType", "GetTypeFromHandle", "GetTypeCode", "GetTypeArray", "GetTypeFromCLSID", "GetTypeFromProgID", "op_Equality", "op_Inequality", "MakeGenericMethodParameter", "MakeGenericSignatureType", "ReflectionOnlyGetType" };
        static readonly Regex AddressOp = new Regex(@"^(ldloca(\.s)?|ldarga(\.s)?|ldflda|ldsflda|ldelema)$", RegexOptions.CultureInvariant);

        /// <summary>A plain `call` of a method other than a constructor: static or not. ILTool's operand does not say, so:
        /// the method metadata of the two dumps when the callee is defined there (staticOf); System.Type's instance methods
        /// (Roslyn calls them with `call` on a typeof receiver); a receiver slot that holds an address (a value-type
        /// instance call); otherwise static.</summary>
        static bool CallIsInstance(IlInstr x, List<HashSet<int>> s, IList<IlInstr> b, IDictionary<string, bool> staticOf, ICollection<string> instanceCalls)
        {
            if (staticOf != null && staticOf.TryGetValue(x.Operand, out var st)) return !st;
            var member = IlParse.MemberName(x.Operand);
            if (IlParse.Owner(x.Operand) == "System.Type" && !TypeStatics.Contains(member)) return true;
            // review round 4: the reviewed call-instance rows of parity-rules.tsv (external instance methods that Roslyn
            // calls with `call`, from R-opt's MemberRef signatures), e.g. ModCore.Mods.ModBase::get_Info
            if (instanceCalls != null && instanceCalls.Contains(IlClassify.MemberKey(x) ?? "")) return true;
            // review round 7 (finding p8c "StackFlow is not followed for NameplatePatch.Install"): with the rows, an external
            // `call` is an instance call exactly when a row lists it. The rows are every HASTHIS MemberRef R-opt calls with
            // `call` (offline verification), named by the generic type definition, so they are matched
            // with every generic argument list of the owner dropped (ILTool prints a nested enumerator as
            // `List`1/Enumerator<T>`, which MemberKey keeps). The address guess below misfired on static calls:
            // `ldsflda _scale; call CultureInfo::get_InvariantCulture; call Double::ToString(IFormatProvider)` took the static
            // getter for an instance call on the address, and the `??` paths met with stack depths 3 and 2. Over every R-opt
            // method (b01j/tools/Compare-FlowModes.ps1) this rule follows 4973 of 4982 bodies, the guess 4905, none only the
            // guess, and both give the same def-use wherever both follow. The guess stays for a flow without rows.
            if (instanceCalls != null) return instanceCalls.Contains(StripGenericArgs(IlParse.Owner(x.Operand)) + "::" + member);
            int k = IlParse.ParamCount(x.Operand);
            if (s.Count > k)
            {
                var below = s[s.Count - k - 1];
                if (below.Count > 0 && below.All(p => p >= 0 && AddressOp.IsMatch(b[p].Op))) return true;
            }
            return false;
        }

        /// <summary>Review round 7: an owner with every generic argument list dropped (`List`1/Enumerator&lt;T&gt;` ->
        /// `List`1/Enumerator`); a '&lt;' that starts a name (compiler-generated `&lt;&gt;c`, `&lt;Install&gt;b__62_4`) is kept.</summary>
        static string StripGenericArgs(string owner)
        {
            var sb = new StringBuilder(); int depth = 0;
            for (int i = 0; i < owner.Length; i++)
            {
                char ch = owner[i];
                if (depth == 0 && ch == '<' && i > 0 && (char.IsLetterOrDigit(owner[i - 1]) || owner[i - 1] == '_')) { depth = 1; continue; }
                if (depth > 0) { if (ch == '<') depth++; else if (ch == '>') depth--; continue; }
                sb.Append(ch);
            }
            return sb.ToString();
        }

        public static StackFlow Of(IlMethod m, IDictionary<string, bool> staticOf = null, ICollection<string> instanceCalls = null)
        {
            var b = m.Body; int n = b.Count;
            var f = new StackFlow { Consumers = new HashSet<int>[n], Popped = new List<HashSet<int>>[n], Pushes = Enumerable.Repeat(-1, n).ToArray() };
            for (int i = 0; i < n; i++) { f.Consumers[i] = new HashSet<int>(); f.Popped[i] = new List<HashSet<int>>(); }
            var state = new List<HashSet<int>>[n];
            var work = new Stack<int>();
            void Merge(int t, List<HashSet<int>> s)
            {
                if (t < 0 || t >= n) return;
                if (state[t] == null) { state[t] = s.Select(x => new HashSet<int>(x)).ToList(); work.Push(t); return; }
                if (state[t].Count != s.Count) { f.Ok = false; return; }
                bool changed = false;
                for (int k = 0; k < s.Count; k++) foreach (var p in s[k]) if (state[t][k].Add(p)) changed = true;
                if (changed) work.Push(t);
            }
            Merge(0, new List<HashSet<int>>());
            foreach (var e in m.Eh)
                Merge(e.HStart, e.Kind == "Catch" || e.Kind == "Filter" ? new List<HashSet<int>> { new HashSet<int> { -2 } } : new List<HashSet<int>>());
            int guard = 0;
            while (work.Count > 0 && f.Ok)
            {
                if (++guard > 400000) { f.Ok = false; break; }
                int i = work.Pop(); var s = state[i]; var x = b[i];
                int pop, push;
                if (x.Op == "ret") { pop = s.Count; push = 0; }
                else if (!IlParse.StackEffect(x, out pop, out push)) { f.Ok = false; break; }
                else if (x.Op == "call" && IlParse.MemberName(x.Operand) != ".ctor" && CallIsInstance(x, s, b, staticOf, instanceCalls)) pop++;
                if (s.Count < pop) { f.Ok = false; break; }
                var popped = s.GetRange(s.Count - pop, pop);
                for (int k = 0; k < popped.Count; k++)
                {
                    if (f.Popped[i].Count <= k) f.Popped[i].Add(new HashSet<int>());
                    foreach (var p in popped[k]) { f.Popped[i][k].Add(p); if (p >= 0) f.Consumers[p].Add(i); }
                }
                f.Pushes[i] = push;
                var next = s.GetRange(0, s.Count - pop).Select(z => new HashSet<int>(z)).ToList();
                for (int k = 0; k < push; k++) next.Add(new HashSet<int> { i });
                switch (IlParse.Flow(x.Op))
                {
                    case FlowControl.Branch:
                        if (x.Op.StartsWith("leave", StringComparison.Ordinal)) next.Clear();
                        foreach (var t in x.Targets ?? new int[0]) Merge(t, next);
                        break;
                    case FlowControl.Cond_Branch:
                        foreach (var t in x.Targets ?? new int[0]) Merge(t, next);
                        Merge(i + 1, next);
                        break;
                    case FlowControl.Return: case FlowControl.Throw: break;
                    default: Merge(i + 1, next); break;
                }
            }
            return f;
        }
    }

    // ==================================================================================================================
    // Classes and their operand lists (M1 B1 review round 3: fail closed, every list is data)
    // ==================================================================================================================
    public sealed class ClassContext
    {
        /// <summary>Normalised C keys of the multi-target patch methods (build/patch-methods.tsv sub '0').</summary>
        public HashSet<string> MultiTargetKeys = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Normalised R and C keys of the HELPER rows of parity-sigmap.tsv.</summary>
        public HashSet<string> HelperKeys = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>M1 B5b (gap G-B5-2): the HELPER rows of the pin-table form (the C key inserts one MethodBase parameter after
        /// a String key): R key -> C key. Their R call operands are not rewritten (the arity differs), HelperArguments pairs
        /// them.</summary>
        public Dictionary<string, string> HelperPairs = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>M1 B5b: the helper-pinkey rows of this part (parity-rules.tsv): pin-table key -> the target key (type, member
        /// and parameter types) the inserted designator must name.</summary>
        public Dictionary<string, string> PinKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>M1 B5b: R's own pin-table rows of this part (the newobj of a helper-pintable constructor in an R method of the
        /// part): key -> (declaring type name, member name, parameter count); null when the part has no such constructor.</summary>
        public Dictionary<string, (string Type, string Member, int Params)> PinTable;
        /// <summary>M1 B5b: the errors found reading R's pin table (duplicate key, a non-constant row).</summary>
        public string PinTableError;
        public bool M1Exit;
        /// <summary>HELPER type bindings of parity-sigmap.tsv: normalised R field key of a run-time Type field
        /// ("Type::Field:System.Type") -> the type the typeof at its call sites must name.</summary>
        public Dictionary<string, string> HelperTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>M1 B10a (CoopSyncFixes: SRC's direct installs look their target up in a run-time Type field, `Mobs.GetMethod(
        /// "X", Flags)` with `Mobs = typeof(ModEntry).Assembly.GetType("<full name>", true)`): TARGET type bindings of
        /// parity-sigmap.tsv, normalised R field key of a run-time Type field ("Type::Field:System.Type") -> the type the
        /// designator's typeof that replaces a lookup in it must name (TargetConversion). Only a lone `ldsfld` of a bound field
        /// as the lookup's receiver is read through it; a field without a row stays "a computed type".</summary>
        public Dictionary<string, string> TargetTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>The part's ModuleId value (NN of parts/NN-X); 0 = not checked.</summary>
        public int ModuleIdValue;
        public IlMethod R, C;
        public MethodDiff Diff;
        /// <summary>Stack def-use of R and C (set by CompareMethod when the method has hunks; null = unknown).</summary>
        public StackFlow RFlow, CFlow;
        /// <summary>Method key -> static, for the methods both dumps define (StackFlow's `call` decision); may be null.</summary>
        public IDictionary<string, bool> StaticOf;
        /// <summary>R-opt's type-origin.tsv (type -> parts/NN-X | pack) and parts.tsv inverted (Alpha2 part name -> NN): the
        /// module a removed part or type name names, for the ModuleId of ModuleHost.Present/TypeIfPresent/TypeAnyState
        /// (M1 B1 review round 2). Null = not known (the cross-module ModuleId cannot be checked and fails).</summary>
        public IDictionary<string, string> RTypeOrigins;
        public IDictionary<string, int> PartNumbers;
        /// <summary>The build's type-origin.tsv (type -> origin): REFL's typed member must belong to another part (review
        /// round 3; null = not known, REFL explains nothing).</summary>
        public IDictionary<string, string> COrigins;
        /// <summary>The reviewed lists of build/gates/parity-rules.tsv and build/hookhub-api.tsv (review round 3: every
        /// acceptance is a listed member; null = no rules, no class explains anything).</summary>
        public ParityRules Rules;
        /// <summary>Review round 4: the counted methods of build/patch-methods.tsv ("Type::Name"): COUNTER explains a
        /// Hit only at the entry of one of them (a hand-written Hit elsewhere is not plumbing).</summary>
        public HashSet<string> CountedKeys = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>M1 B5a: the native-hook probes of build/patch-methods.tsv (kind probe): "Type::Name" -> the part number
        /// (NN of its part column). HOOK accepts an AddEvent probe designator only for one of its own part (ProbeForm).</summary>
        public Dictionary<string, int> ProbeParts = new Dictionary<string, int>(StringComparer.Ordinal);
        /// <summary>M1 B3a (gap G-B3-3): the counted methods with their signature (normalised C key "Type::Name|Sig"): the one
        /// method of each CountedKeys name; an overloaded counted name contributes none. Null = not resolved (tests that set
        /// only CountedKeys): then the name alone decides, as before.</summary>
        public HashSet<string> CountedMethods;
        /// <summary>Review round 4: the reported transpilers of build/transpilers.tsv ("Type::Name"): REPORT explains a
        /// Matched only inside one of them.</summary>
        public HashSet<string> ReportedTranspilers = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>M1 B7a (gap G3-P-4): the reported transpilers ("Type::Method") with more than one build/transpilers.tsv row
        /// (one per target); their report is Matched(slot, n, __originalMethod).</summary>
        public HashSet<string> ReportedMultiTranspilers = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Review round 4: REFL bindings of parity-sigmap.tsv: normalised R field key of a cached reflection
        /// field ("Type::Field:System.Reflection.MethodInfo") -> the typed member it held ("Owner::Member").</summary>
        public Dictionary<string, string> ReflBindings = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>Review round 6 (finding "ENTRY cannot explain the design's entry form"): the part types whose base changes
        /// from an entry-base row to System.Object (ClassifyTypeMeta "ENTRY"); a method of one of them that an entry-override
        /// row names may drop Virtual (CompareMethod).</summary>
        public HashSet<string> EntryTypes = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>The call-instance rows of the rules (StackFlow).</summary>
        public ICollection<string> InstanceCalls => Rules == null ? null : instanceCalls ?? (instanceCalls = new HashSet<string>(Rules.All("call-instance").Select(kv => kv.Key), StringComparer.Ordinal));
        HashSet<string> instanceCalls;
    }

    /// <summary>The reviewed operand lists of the plumbing classes (M1 B1 review round 3, "fail closed"): one row per exact
    /// member, type, string or mapping, each with the SRC file:line or design section that justifies it, in
    /// build/gates/parity-rules.tsv (rule, value, extra, source); the HookHub API surface in build/hookhub-api.tsv (member,
    /// role, source), shared with build/lib/PartsPass.cs. Anything not listed is no plumbing.</summary>
    public sealed class ParityRules
    {
        /// <summary>Every rule id of parity-rules.tsv, with the meaning of its 'extra' column ('-' = none).</summary>
        public static readonly Dictionary<string, string> Known = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pin-member"] = "-", ["pin-type"] = "-", ["pin-message"] = "-", ["pin-hex"] = "-", ["pin-support"] = "-",
            ["proxyv-type"] = "-", ["proxyv-support"] = "-", ["proxyv-added"] = "-",
            // M1 B5b (D-M1-12): the constant a removed verifier's verdict becomes (PROXYV, CheckProxyCore)
            ["proxyv-core"] = "-",
            ["find-lookup"] = "-", ["find-support"] = "-", ["find-added"] = "anchor|support", ["transitional-added"] = "-",
            // review round 4 (fail closed): exact pairs "R member>C member" with their argument roles ("roles>roles")
            ["find-pair"] = "roles", ["transitional-pair"] = "roles", ["transitional-support"] = "-",
            ["refl-access"] = "read|write|invoke", ["refl-support"] = "-",
            // review round 7: kind 'event' (Type.GetEvent -> HookHub.Event, the standalone native-event conversion)
            ["target-lookup"] = "method|ctor|property|getter|setter|event", ["target-support"] = "-|getter|setter", ["target-added"] = "-",
            // M1 B3a (gap G-B3-8): kind 'reverse' (Harmony.ReversePatch -> HookHub.ReversePatch, ReverseArguments)
            ["hook-install"] = "patch|unpatch|add|remove|reverse", ["hook-support"] = "-",
            // M1 B2c (gap G-B2-1): gate-member maps an exact old gate member (operand with signature, a field as Owner::name:Type)
            // to the exact FaultGate member ("member" or "member conv.<x>" when the site converts the result, e.g. an Int32
            // count from FaultGate.Faults); gate-policy names the FaultPolicies member of each old gate type
            ["gate-type"] = "-", ["gate-member"] = "member", ["gate-added"] = "-", ["gate-policy"] = "member",
            // M1 B8a (gap G2-B8-1): gate-sink names the line sink field (Owner::name) a converted old gate type's FaultGate gets
            ["gate-sink"] = "member",
            ["entry-base"] = "-", ["entry-param"] = "-", ["entry-removed"] = "-", ["entry-added"] = "-",
            // review round 6: the ModBase virtuals an entry overrides ("Name|Sig" of the method key); without the base the
            // method may drop Virtual (or gain Final|NewSlot as an interface implementation)
            ["entry-override"] = "-",
            // review round 4: NAME takes the exact Alpha2 type-name strings (was the prefix "DeadCellsMultiplayerMod.")
            ["name-string"] = "-", ["name-lookup"] = "-", ["name-support"] = "-",
            ["breadcrumb-call"] = "-", ["report-count"] = "-", ["ctx-removed"] = "-", ["ctx-added"] = "-",
            // M1 B5b (migration design 2.2 row 3): the LastStep tail a part appends to its STALL lines; extra = the part (NN) whose
            // lines may append it (BREADCRUMB, CheckCrumbTail)
            ["breadcrumb-tail"] = "part",
            // M1 B5b (gap G-B5-2, HELPER's pin-table form): helper-pinkey value "<NN>:<key>", extra = the target key the typed
            // argument at that key's site names; helper-pintable value = R's pin-table row constructor, extra = the argument
            // positions of key, declaring type, member and parameter count ("0,2,3,4")
            ["helper-pinkey"] = "member", ["helper-pintable"] = "member",
            ["ilread-removed"] = "-", ["ilread-added"] = "-", ["pinmove-const"] = "hex8", ["pinmove-support"] = "-",
            // M1 B3 fixes round 2 (D-M1-08): the DCCM framework files whose pin check a part keeps (value = the file name of
            // EnvironmentPins.PinnedFiles, extra = the first 8 hex digits of its pin) and the status read a converted check
            // calls (PIN, CheckFilePin)
            ["pin-file"] = "hex8", ["pin-file-added"] = "-",
            ["modulehost-other"] = "-", ["local-type-change"] = "class",
            // review round 4: external instance methods R-opt calls with a plain `call` (StackFlow's receiver decision)
            ["call-instance"] = "-",
        };
        /// <summary>Argument roles of a find-pair / transitional-pair row (review round 4): the String parameters of the R
        /// member and the ModuleId/String parameters of the C member (or the typeof of "typeof"), in order. part = an
        /// Alpha2 part name (R-opt parts.tsv: its module NN); type = a type name; module = a ModuleId constant.</summary>
        public static readonly string[] Roles = { "part", "type", "module" };
        /// <summary>The HookHub members G-PARITY and the parts pass know, by role (build/hookhub-api.tsv may list a subset;
        /// a member it does not list is no plumbing).</summary>
        public static readonly Dictionary<string, string[]> HubRoles = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["install"] = new[] { "Patch" }, ["install-native"] = new[] { "AddEvent" }, ["uninstall"] = new[] { "Unpatch" },
            ["uninstall-native"] = new[] { "Remove" }, ["report"] = new[] { "Matched" },
            ["target"] = new[] { "Method", "Ctor", "Getter", "Setter", "Explicit", "Dccm", "Nested" }, ["event"] = new[] { "Event" },
            ["patch"] = new[] { "Prefix", "Postfix", "Finalizer", "Transpiler" },
            // M1 B3a (gap G-B3-8): the reviewed reverse-patch route (Harmony.ReversePatch stays a deny-list row in parts/)
            ["reverse"] = new[] { "ReversePatch" },
        };
        public const string HookHub = "TwinCells.Platform.HookHub";
        public readonly List<string> Errors = new List<string>();
        readonly Dictionary<string, Dictionary<string, string>> rows = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        readonly Dictionary<string, string> hub = new Dictionary<string, string>(StringComparer.Ordinal);   // member key -> role
        public int RuleRows, HubRows;

        public static ParityRules Parse(IEnumerable<string> ruleLines, IEnumerable<string> hubLines)
        {
            var p = new ParityRules();
            foreach (var k in Known.Keys) p.rows[k] = new Dictionary<string, string>(StringComparer.Ordinal);
            int n = 0;
            foreach (var raw in ruleLines ?? new string[0])
            {
                n++;
                var l = (raw ?? "").TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.Split('\t');
                string at = "parity-rules.tsv:" + n + ": ";
                if (c.Length != 4) { p.Errors.Add(at + "4 columns (rule, value, extra, source) expected"); continue; }
                if (!Known.TryGetValue(c[0], out var extras)) { p.Errors.Add(at + "unknown rule '" + c[0] + "'"); continue; }
                if (c[1].Length == 0) { p.Errors.Add(at + "empty value"); continue; }
                if (c[3].Trim().Length == 0 || c[3] == "-") { p.Errors.Add(at + "a reviewed row names its source (SRC file:line or design section)"); continue; }
                if (extras == "part" ? !Regex.IsMatch(c[2], "^[0-9]{2}$") : extras == "-" ? c[2] != "-" : extras == "member" || extras == "hex8" || extras == "class" || extras == "roles" ? c[2] == "-" || c[2].Length == 0 : Array.IndexOf(extras.Split('|'), c[2]) < 0)
                { p.Errors.Add(at + "rule " + c[0] + ": extra '" + c[2] + "' is not " + extras); continue; }
                if (extras == "hex8" && !Regex.IsMatch(c[2], "^[0-9A-F]{8}$")) { p.Errors.Add(at + c[0] + ": extra must be 8 upper-case hex digits"); continue; }
                if (extras == "roles")
                {
                    // review round 4: value "R member>C member" (C member "typeof" for a typeof), extra "roles>roles"
                    var v = c[1].Split('>'); var r = c[2].Split('>');
                    bool rolesOk = r.Length == 2 && r.All(side => side.Length > 0 && side.Split(',').All(x => Array.IndexOf(Roles, x) >= 0));
                    if (v.Length != 2 || v[0].IndexOf("::", StringComparison.Ordinal) < 0 || (v[1] != "typeof" && v[1].IndexOf("::", StringComparison.Ordinal) < 0) || !rolesOk)
                    { p.Errors.Add(at + "rule " + c[0] + ": value must be 'R member>C member' (C member 'typeof' allowed) and extra 'roles>roles' (" + string.Join(", ", Roles) + ")"); continue; }
                }
                if (p.rows[c[0]].ContainsKey(c[1])) { p.Errors.Add(at + "duplicate " + c[0] + " row " + c[1]); continue; }
                p.rows[c[0]][c[1]] = c[2];
                p.RuleRows++;
            }
            n = 0;
            foreach (var raw in hubLines ?? new string[0])
            {
                n++;
                var l = (raw ?? "").TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.Split('\t');
                string at = "hookhub-api.tsv:" + n + ": ";
                if (c.Length != 3) { p.Errors.Add(at + "3 columns (member, role, source) expected"); continue; }
                if (!HubRoles.TryGetValue(c[1], out var names)) { p.Errors.Add(at + "unknown role '" + c[1] + "'"); continue; }
                if (Array.IndexOf(names, c[0]) < 0) { p.Errors.Add(at + "HookHub." + c[0] + " is not a " + c[1] + " member G-PARITY and the parts pass know (" + string.Join(", ", names) + ")"); continue; }
                if (c[2].Trim().Length == 0 || c[2] == "-") { p.Errors.Add(at + "a reviewed row names its source"); continue; }
                var key = HookHub + "::" + c[0];
                if (p.hub.ContainsKey(key)) { p.Errors.Add(at + "duplicate member " + c[0]); continue; }
                p.hub[key] = c[1];
                p.HubRows++;
            }
            return p;
        }

        /// <summary>Review round 4: the pair rows of a rule whose R member is rMember ("R>C" -> C member, roles).</summary>
        public IEnumerable<(string C, string RRoles, string CRoles)> Pairs(string rule, string rMember)
        {
            foreach (var kv in All(rule))
            {
                var v = kv.Key.Split('>'); var r = kv.Value.Split('>');
                if (v.Length == 2 && r.Length == 2 && v[0] == rMember) yield return (v[1], r[0], r[1]);
            }
        }
        public bool PairR(string rule, string rMember) => rMember != null && Pairs(rule, rMember).Any();
        public bool PairC(string rule, string cMember) => cMember != null && All(rule).Any(kv => kv.Key.EndsWith(">" + cMember, StringComparison.Ordinal));
        public bool Has(string rule, string value) => value != null && rows.TryGetValue(rule, out var d) && d.ContainsKey(value);
        public string Extra(string rule, string value) => value != null && rows.TryGetValue(rule, out var d) && d.TryGetValue(value, out var e) ? e : null;
        public IEnumerable<KeyValuePair<string, string>> All(string rule) => rows.TryGetValue(rule, out var d) ? d : Enumerable.Empty<KeyValuePair<string, string>>();
        /// <summary>The role of a HookHub member key ("TwinCells.Platform.HookHub::Patch"), or null.</summary>
        public string HubRole(string memberKey) => memberKey != null && hub.TryGetValue(memberKey, out var r) ? r : null;
        /// <summary>A listed type (exact ILTool name, '/' for nesting) or a type nested in one.</summary>
        public bool TypeListed(string rule, string type)
        {
            if (type == null) return false;
            for (var t = type; ; )
            {
                if (Has(rule, t)) return true;
                int s = t.LastIndexOf('/'); if (s < 0) return false;
                t = t.Substring(0, s);
            }
        }
    }

    public enum Role { None, Support, Anchor }

    /// <summary>A plumbing class. Review round 3: each instruction gets a role per side from the reviewed lists: Anchor (the
    /// class's own material: a pin, a verifier member, a lookup, an install, a gate member, ...), Support (an instruction
    /// the class may remove or add only when it is tied to an anchor of the same hunk side, see IlClassify.TieCheck) or
    /// None (not allowed). Neutral instructions follow IlClassify.NeutralRule.</summary>
    public sealed class ClassRule
    {
        public string Name;
        public Func<IlInstr, ClassContext, Role> RemovedRole = (x, c) => Role.None, AddedRole = (x, c) => Role.None;
        public bool NeutralRemoved = true, NeutralAdded = true;
        /// <summary>The hunk must remove (add) an anchor of this class.</summary>
        public bool RequireRemovedAnchor, RequireAddedAnchor;
        /// <summary>Support instructions of this side must be tied to an anchor (IlClassify.TieCheck).</summary>
        public bool TieRemoved, TieAdded;
        /// <summary>Extra structural check; null = OK, else the reason.</summary>
        public Func<Hunk, ClassContext, string> Check;
        /// <summary>The part of Check that also holds when the class explains a hunk together with another (A+B).</summary>
        public Func<Hunk, ClassContext, string> PairCheck;
        /// <summary>The neutral-instruction rule (IlClassify.NeutralRule) applies; false for the classes whose Check
        /// prescribes every instruction (COUNTER, BREADCRUMB).</summary>
        public bool NeutralRule = true;
        /// <summary>A removal class (PIN, PROXYV): a removed condition (a conditional branch that pops a value the class
        /// owns), unconditional branches and leave, and the exception pop of a removed catch handler may go with it; and a
        /// support instruction is also tied when it lies in the block a tied condition guards.</summary>
        public bool RemovalSinks;
        /// <summary>The added side may hold no store, pop or branch (REPORT, ENTRY; review finding on neutral instructions).</summary>
        public bool NoAddedSinks;
        public bool AllowsRemoved(IlInstr x, ClassContext c) => (NeutralRemoved && IlClassify.IsNeutral(x)) || RemovedRole(x, c) != Role.None;
        public bool AllowsAdded(IlInstr x, ClassContext c) => (NeutralAdded && IlClassify.IsNeutral(x)) || AddedRole(x, c) != Role.None;
        public bool OwnsRemoved(IlInstr x, ClassContext c) => RemovedRole(x, c) != Role.None;
        public bool OwnsAdded(IlInstr x, ClassContext c) => AddedRole(x, c) != Role.None;
        public bool HasRemovedAnchor(Hunk h, ClassContext c) => h.Removed.Any(x => RemovedRole(x, c) == Role.Anchor);
        public bool HasAddedAnchor(Hunk h, ClassContext c) => h.Added.Any(x => AddedRole(x, c) == Role.Anchor);
        /// <summary>The class takes part in a pair explanation (A+B): its required anchors are there, and it has one.</summary>
        public bool Present(Hunk h, ClassContext c) => (!RequireRemovedAnchor || HasRemovedAnchor(h, c)) && (!RequireAddedAnchor || HasAddedAnchor(h, c)) &&
                                                       (HasRemovedAnchor(h, c) || HasAddedAnchor(h, c));
    }

    public static class IlClassify
    {
        static Regex R(string s) => new Regex("^(?:" + s + ")$", RegexOptions.CultureInvariant);

        static readonly Regex Neutral = R(@"(nop|ldloc(\.[0-3]|\.s)?|stloc(\.[0-3]|\.s)?|ldarg(\.[0-3]|\.s)?|starg(\.s)?|ldloca(\.s)?|ldarga(\.s)?|ldnull|ldc\.(i4(\.[0-8]|\.m1|\.s)?|i8|r4|r8)|dup|pop|br(\.s)?|brtrue(\.s)?|brfalse(\.s)?|beq(\.s)?|bne\.un(\.s)?|bge(\.un)?(\.s)?|bgt(\.un)?(\.s)?|ble(\.un)?(\.s)?|blt(\.un)?(\.s)?|leave(\.s)?|ceq|cgt(\.un)?|clt(\.un)?|conv\.[a-z0-9.]+|ldlen|add|sub|and|or|xor|not|neg)( .*)?");
        public static bool IsNeutral(IlInstr x) => Neutral.IsMatch(x.Text);

        /// <summary>The structure of a breadcrumb exit mark (return value kept in a local across the finally).</summary>
        const string CrumbStructure = @"(stloc(\.[0-3]|\.s)?|ldloc(\.[0-3]|\.s)?|br(\.s)?|nop)( .*)?";
        static readonly Regex CrumbStructureRx = R(CrumbStructure);
        static readonly Regex Hex64 = new Regex(@"^[0-9A-Fa-f]{64}$", RegexOptions.CultureInvariant);
        static readonly Regex StepName = new Regex(@"^p(\d+)\.[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)*$", RegexOptions.CultureInvariant);
        const string FaultGateType = "TwinCells.Platform.FaultGate";
        const string ModuleContextType = "TwinCells.Platform.ModuleContext";

        // ------------------------------------------------------------------ instruction facts
        static readonly HashSet<string> MemberOps = new HashSet<string>(StringComparer.Ordinal) { "call", "callvirt", "newobj", "ldftn", "ldvirtftn", "ldsfld", "ldfld", "stsfld", "stfld", "ldsflda", "ldflda" };
        static readonly HashSet<string> FieldOps = new HashSet<string>(StringComparer.Ordinal) { "ldsfld", "ldfld", "stsfld", "stfld", "ldsflda", "ldflda" };
        static bool IsMemberOp(IlInstr x) => MemberOps.Contains(x.Op) && x.Operand.IndexOf("::", StringComparison.Ordinal) > 0;
        static bool IsFieldOp(IlInstr x) => FieldOps.Contains(x.Op);
        static bool IsLoad(IlInstr x) => x.Op == "ldsfld" || x.Op == "ldfld";
        static bool IsStore(IlInstr x) => x.Op == "stsfld" || x.Op == "stfld";
        static bool IsCallLike(IlInstr x) => x.Op == "call" || x.Op == "callvirt" || x.Op == "newobj";
        static bool IsExc(IlInstr x) => x.Op == "ret" || x.Op == "throw" || x.Op == "rethrow";
        static bool IsTypeofCall(IlInstr x) => x.Op == "call" && x.Operand.StartsWith("System.Type::GetTypeFromHandle|", StringComparison.Ordinal);
        static bool IsLdstr(IlInstr x) => x.Op == "ldstr";
        static bool IsDelegateCtor(IlInstr x) => x.Op == "newobj" && x.Operand.EndsWith("::.ctor|Void(Object,IntPtr)", StringComparison.Ordinal);
        static bool IsArrayEmptyOfType(IlInstr x) => x.Op == "call" && MemberKey(x) == "System.Array::Empty" && x.Operand.EndsWith("<System.Type>", StringComparison.Ordinal);
        static bool IsNewarr(IlInstr x, string type) => x.Op == "newarr" && x.Operand == type;
        static bool IsBranchOp(IlInstr x) => x.Targets != null;
        static bool IsLdc(IlInstr x) => IlParse.LdcValue(x).HasValue;
        static bool Hex64Str(IlInstr x) { var v = IlParse.LdstrValue(x); return v != null && Hex64.IsMatch(v); }

        /// <summary>"Owner::Member" of a member instruction, the owner without generic arguments ("List`1<Int32>" -> "List`1").</summary>
        public static string MemberKey(IlInstr x) => x == null || x.Operand.IndexOf("::", StringComparison.Ordinal) < 0 ? null : StripGenerics(IlParse.Owner(x.Operand)) + "::" + IlParse.MemberName(x.Operand);
        public static string StripGenerics(string owner)
        {
            var sb = new StringBuilder(); int depth = 0;
            for (int i = 0; i < owner.Length; i++)
            {
                char ch = owner[i];
                if (depth == 0 && ch == '<' && i > 0 && char.IsDigit(owner[i - 1]))
                {
                    int k = i - 1; while (k >= 0 && char.IsDigit(owner[k])) k--;
                    if (k >= 0 && owner[k] == '`') { depth = 1; continue; }
                }
                if (depth > 0) { if (ch == '<') depth++; else if (ch == '>') depth--; continue; }
                sb.Append(ch);
            }
            return sb.ToString();
        }
        static string OwnerType(IlInstr x) => x.Operand.IndexOf("::", StringComparison.Ordinal) < 0 ? null : StripGenerics(IlParse.Owner(x.Operand));
        /// <summary>The type of a field operand ("Owner::name:Type").</summary>
        static string FieldType(IlInstr x)
        {
            int c = x.Operand.IndexOf("::", StringComparison.Ordinal); if (c < 0) return null;
            int t = x.Operand.IndexOf(':', c + 2); return t < 0 ? null : x.Operand.Substring(t + 1);
        }
        static bool In(ClassContext c, string rule, IlInstr x) => c?.Rules != null && IsMemberOp(x) && c.Rules.Has(rule, MemberKey(x));
        static string Hub(ClassContext c, IlInstr x) => c?.Rules == null || x.Op != "call" ? null : c.Rules.HubRole(MemberKey(x));
        static bool HubInstall(ClassContext c, IlInstr x) { var r = Hub(c, x); return r == "install" || r == "install-native" || r == "uninstall" || r == "uninstall-native" || r == "reverse"; }
        static bool HubDesignator(ClassContext c, IlInstr x) { var r = Hub(c, x); return r == "target" || r == "patch" || r == "event"; }
        static bool HarmonyField(IlInstr x) => IsFieldOp(x) && FieldType(x) == "HarmonyLib.Harmony";
        static bool PinHex(ClassContext c, IlInstr x) { var v = IlParse.LdstrValue(x); return v != null && c?.Rules != null && Regex.IsMatch(v, "^[0-9A-Fa-f]+$") && c.Rules.Has("pin-hex", v.Length.ToString(CultureInfo.InvariantCulture)); }
        static bool StepNameOk(ClassContext c, string v)
        {
            var m = v == null ? null : StepName.Match(v);
            if (m == null || !m.Success) return false;
            return c == null || c.ModuleIdValue <= 0 || int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) == c.ModuleIdValue;
        }
        /// <summary>A typed member of a part type of another part (REFL is cross-part only, infra.md 4.4 and D-M1-05).</summary>
        static bool OtherPartMember(ClassContext c, IlInstr x)
        {
            if (c?.COrigins == null) return false;
            var owner = OwnerType(x); if (owner == null) return false;
            if (!c.COrigins.TryGetValue(owner.Split('/')[0], out var o) || !o.StartsWith("parts/", StringComparison.Ordinal) || o.Contains("+")) return false;
            return c.ModuleIdValue <= 0 || !int.TryParse(o.Substring(6, Math.Min(2, o.Length - 6)), NumberStyles.None, CultureInfo.InvariantCulture, out var nn) || nn != c.ModuleIdValue;
        }
        public static bool IsCrumb(IlInstr x, ClassContext c) => x.Op == "call" && In(c, "breadcrumb-call", x);

        static Role A(bool anchor) => anchor ? Role.Anchor : Role.None;
        static Role AS(bool anchor, bool support) => anchor ? Role.Anchor : support ? Role.Support : Role.None;

        // ------------------------------------------------------------------ the classes
        public static readonly ClassRule[] Rules =
        {
            // PIN (infra.md 4.4): anchors are listed pin material only (PackPins and the part hash wrappers, pin fields and
            // types, 64-hex literals, the listed Alpha2 pin messages); the generic APIs of a pin check (File.Exists,
            // string comparison, Path, Version, ret/throw, ...) are support and need a tie to an anchor (review round 3:
            // the substring rules let ordinary guards pass as PIN).
            // M1 B3 fixes round 2 (D-M1-08, CheckFilePin): the added side may convert a DCCM framework file pin check, the
            // pin-file-added status read (EnvironmentPins.FileMatches) is its anchor and its constant file name support tied
            // to it; a hunk that removes such a pin without moving or converting it is refused
            new ClassRule { Name = "PIN", NeutralAdded = false, RemovalSinks = true, RequireRemovedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(In(c, "pin-member", x) || (IsMemberOp(x) && c?.Rules != null && c.Rules.TypeListed("pin-type", OwnerType(x))) || PinHex(c, x) ||
                                           (IsLdstr(x) && c?.Rules != null && c.Rules.Has("pin-message", IlParse.LdstrValue(x))),
                                           (IsCallLike(x) && In(c, "pin-support", x)) || IsExc(x) || x.Op == "ldtoken" || IsLdstr(x) || IsLoad(x)),
                AddedRole = (x, c) => AS(In(c, "pin-file-added", x), IsBranchOp(x) || IsLdstr(x)),
                Check = CheckFilePin, PairCheck = CheckFilePin },
            // M1 B3a (gap G-B3-10): the added side may read a status member of a proxyv-added row (infra.md:1021 "nothing, or
            // EnvironmentPins/ModuleHost status reads") in place of the removed verifier; the read is the added anchor, and its
            // constant string argument (a file name) is support tied to it. Branches and constants stay neutral support.
            // M1 B5b (D-M1-12): a field that printed a verifier's verdict prints the constant of a proxyv-core row ("core"): the
            // added constant is an anchor, and so is the removed load of the verifier's out local; CheckProxyCore checks that
            // each constant takes exactly the place of a removed verifier value
            new ClassRule { Name = "PROXYV", NeutralAdded = false, RemovalSinks = true, RequireRemovedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS((IsMemberOp(x) && c?.Rules != null && c.Rules.TypeListed("proxyv-type", OwnerType(x))) || ProxyOutLoad(x, c),
                                           (IsCallLike(x) && In(c, "proxyv-support", x)) || IsExc(x) || x.Op == "ldtoken" || IsLdstr(x) || IsLoad(x)),
                AddedRole = (x, c) => AS(In(c, "proxyv-added", x) || ProxyCore(x, c), IsBranchOp(x) || IsLdc(x) || IsLdstr(x)),
                Check = CheckProxyCore, PairCheck = CheckProxyCore },
            // FIND (review round 4): the removed lookups are the R members of find-pair rows, each paired in order with the
            // replacement its row names (a typeof, ModuleHost.Present), the arguments compared by role
            new ClassRule { Name = "FIND", RequireRemovedAnchor = true, RequireAddedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(IsCall(x) && c?.Rules != null && c.Rules.PairR("find-pair", MemberKey(x)),
                                           In(c, "find-support", x) || (In(c, "find-lookup", x) && !c.Rules.PairR("find-pair", MemberKey(x))) || IsLdstr(x) || x.Op == "ldelem.ref" || x.Op == "castclass" || x.Op == "isinst"),
                AddedRole = (x, c) => AS(x.Op == "ldtoken" || (IsCall(x) && c?.Rules != null && c.Rules.PairC("find-pair", MemberKey(x))) || (In(c, "find-added", x) && c.Rules.Extra("find-added", MemberKey(x)) == "anchor"),
                                         IsTypeofCall(x) || (In(c, "find-added", x) && c.Rules.Extra("find-added", MemberKey(x)) == "support")),
                Check = (h, c) => CheckFind(h, c) ?? Pairs(h, c, "find-pair"), PairCheck = (h, c) => TypeofsNamed(h) ?? Pairs(h, c, "find-pair") },
            // REFL (review round 4): the arguments of the converted access are compared position by position, and a
            // cached reflection field is accepted only through a REFL binding of parity-sigmap.tsv
            new ClassRule { Name = "REFL", RequireRemovedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(In(c, "refl-access", x),
                                           In(c, "refl-support", x) || x.Op == "castclass" || x.Op == "isinst" || x.Op == "unbox.any" || x.Op == "unbox" || x.Op == "box" ||
                                           x.Op == "ldtoken" || IsLdstr(x) || IsNewarr(x, "System.Object") || x.Op == "stelem.ref" || (IsLoad(x) && c != null && c.ReflBindings.ContainsKey(x.Operand))),
                AddedRole = (x, c) => AS((x.Op == "ldsfld" || x.Op == "ldfld" || x.Op == "stsfld" || x.Op == "stfld" || x.Op == "ldsflda" || x.Op == "ldflda" || x.Op == "call" || x.Op == "callvirt") && OtherPartMember(c, x),
                                         x.Op == "castclass" || x.Op == "isinst" || x.Op == "unbox.any" || x.Op == "box"),
                Check = (h, c) => CheckRefl(h, c) ?? ReflArguments(h, c) },
            // TARGET: a member lookup -> its HookHub designator (LookupBalance pairs them in order and checks kind, name,
            // declaring type and parameter types). Review round 7: the native-event lookup Type.GetEvent (target-lookup row
            // of kind 'event') -> HookHub.Event standalone (EventConversion: type and name; finding "G-PARITY cannot explain
            // the native-event conversion of any SRC site"), and the (MethodInfo)/(ConstructorInfo) cast whose only producer
            // is a target designator (DesignatorCast; finding "TARGET rejects ... a target held in a MethodInfo variable")
            new ClassRule { Name = "TARGET", RequireAddedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(In(c, "target-lookup", x),
                                           In(c, "target-support", x) || x.Op == "ldtoken" || IsLdstr(x) || IsNewarr(x, "System.Type") || x.Op == "stelem.ref"),
                AddedRole = (x, c) => AS(Hub(c, x) == "target" || Hub(c, x) == "event",
                                         x.Op == "ldtoken" || IsTypeofCall(x) || IsNewarr(x, "System.Type") || x.Op == "stelem.ref" || IsArrayEmptyOfType(x) || IsLdstr(x) || In(c, "target-added", x) ||
                                         DesignatorCast(c, x)),
                Check = (h, c) => LdstrSubset(h), PairCheck = (h, c) => LdstrSubset(h) },
            // HOOK: installs are the listed Harmony/EventInfo members and the HookHub install members of hookhub-api.tsv;
            // a store of a Harmony field is accepted only when the hunk removes the same store (review round 3: an added
            // `_harmony = null` passed)
            new ClassRule { Name = "HOOK", TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(In(c, "hook-install", x),
                                           In(c, "hook-support", x) || x.Op == "ldtoken" || x.Op == "ldftn" || x.Op == "ldvirtftn" || IsDelegateCtor(x) || HarmonyField(x) ||
                                           IsLdstr(x) || IsNewarr(x, "System.Type") || x.Op == "stelem.ref"),
                AddedRole = (x, c) => AS(HubInstall(c, x),
                                         HubDesignator(c, x) || x.Op == "ldtoken" || IsTypeofCall(x) || x.Op == "ldftn" || IsDelegateCtor(x) || HarmonyField(x) ||
                                         IsLdstr(x) || IsNewarr(x, "System.Type") || x.Op == "stelem.ref" || IsArrayEmptyOfType(x)),
                // M1 B5a: an AddEvent probe name (ProbeNames) is no string the hunk must remove
                Check = (h, c) => LdstrSubset(h, ProbeNames(h, c)) ?? (h.Removed.Any(x => In(c, "hook-install", x)) || h.Added.Any(x => HubInstall(c, x)) ? null : "no install operation (hook-install / hookhub-api.tsv)") ?? PairedHarmonyStores(h),
                PairCheck = (h, c) => LdstrSubset(h, ProbeNames(h, c)) ?? PairedHarmonyStores(h) },
            // GATE: the old gate types are the reviewed list of infra.md 1.5 (review round 3: '*Gate'/'*Breaker' matched part
            // behaviour types); each removed gate member pairs with the FaultGate member a gate-member row names (B2c, gap
            // G-B2-1: exact members with signature, the policy form of B2a: the constructor's FaultPolicy argument is the
            // ldsfld of the old type's gate-policy row and its owner a constant string, CheckGateMap). Support, tied: that
            // ldsfld and that ldstr as constructor arguments; a removed `volatile.` prefix of a removed gate field read
            new ClassRule { Name = "GATE", TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS((IsMemberOp(x) && c?.Rules != null && (c.Rules.Has("gate-type", OwnerType(x)) || (IsFieldOp(x) && c.Rules.Has("gate-type", FieldType(x))))) || GateRetyped(x, c, true),
                                           x.Op == "volatile."),
                AddedRole = (x, c) => AS((IsMemberOp(x) && (OwnerType(x) == FaultGateType || In(c, "gate-added", x) || (IsFieldOp(x) && FieldType(x) == FaultGateType))) || GateRetyped(x, c, false),
                                         (x.Op == "ldsfld" && (IsGatePolicy(c, MemberKey(x)) || IsGateSink(c, MemberKey(x)))) || IsLdstr(x) || x.Op == "dup"),
                Check = (h, c) => CheckGateMap(h, c) ?? CheckGatePolicy(h, c), PairCheck = (h, c) => CheckGateMap(h, c) ?? CheckGatePolicy(h, c) },
            new ClassRule { Name = "ENTRY", NoAddedSinks = true,
                RemovedRole = (x, c) => A(In(c, "entry-removed", x)),
                AddedRole = (x, c) => A(In(c, "entry-added", x)),
                Check = (h, c) => h.Removed.Any(x => x.Op == "call" && IlParse.MemberName(x.Operand) == ".ctor") && h.Added.Any(x => x.Op == "call" && IlParse.MemberName(x.Operand) == ".ctor") ? null : "no base constructor call replaced" },
            new ClassRule { Name = "NAME", RequireAddedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(In(c, "name-lookup", x),
                                           In(c, "name-support", x) || x.Op == "ldtoken" || (IsLdstr(x) && c?.Rules != null && c.Rules.Has("name-string", IlParse.LdstrValue(x)))),
                AddedRole = (x, c) => AS(x.Op == "ldtoken", IsTypeofCall(x)),
                // review round 7: the lookups pair with the typeofs in order (NamePairs), alone and in a pair explanation
                Check = CheckName, PairCheck = (h, c) => TypeofsNamed(h) ?? NamePairs(h, c) },
            new ClassRule { Name = "BREADCRUMB", NeutralRemoved = false, NeutralAdded = false, NeutralRule = false,
                RemovedRole = (x, c) => x.Op == "ret" ? Role.Anchor : Role.None,
                AddedRole = (x, c) => IsCrumb(x, c) || (IsLdstr(x) && StepNameOk(c, IlParse.LdstrValue(x))) || x.Op == "endfinally" || x.Op == "ret" || x.Op.StartsWith("leave", StringComparison.Ordinal) ||
                                      CrumbStructureRx.IsMatch(x.Text) || CrumbTailPiece(x, c) ? Role.Anchor : Role.None,
                Check = CheckBreadcrumb },
            new ClassRule { Name = "COUNTER", NeutralRemoved = false, NeutralAdded = false, NeutralRule = false,
                AddedRole = (x, c) => x.Text == "ldc.i4 <slot>" || IsLdc(x) || x.Op.StartsWith("ldarg", StringComparison.Ordinal) || x.Op == "ldnull" ||
                                      x.Text == IlParse.HitPrefix + ")" || x.Text == IlParse.HitPrefix + ",Int32)" ? Role.Anchor : Role.None,
                Check = CheckCounter },
            // review round 3: the count is a local, an Int32 field, ldlen or a listed Count/Length getter (no I/O getter)
            // M1 B3a (gap G-B3-2): the field a count may be read from is a hoisted local of the reporting iterator's own state
            // machine (CheckReport/ReportCountForm decide the exact forms)
            new ClassRule { Name = "REPORT", NeutralRemoved = false, NoAddedSinks = true,
                AddedRole = (x, c) => (x.Op == "ldfld" && c?.C != null && OwnerType(x) == c.C.Type) || In(c, "report-count", x) || IlParse.IsMatchedCall(x.Text) ? Role.Anchor : Role.None,
                Check = CheckReport },
            // CTX (review round 4): the ModuleContext field read is a field of the part's own type
            new ClassRule { Name = "CTX", RequireRemovedAnchor = true, RequireAddedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(In(c, "ctx-removed", x), x.Op == "ldtoken" || IsTypeofCall(x) || IsLdstr(x)),
                AddedRole = (x, c) => AS(In(c, "ctx-added", x), IsLoad(x) && FieldType(x) == ModuleContextType),
                Check = CheckCtx },
            // ILREAD (review round 4): exactly GetMethodBody().GetILAsByteArray() (or its `?.` form) -> IlBytes.Get, on the
            // same MethodBase (the receiver compared)
            new ClassRule { Name = "ILREAD", RequireRemovedAnchor = true, RequireAddedAnchor = true, NeutralRule = false,
                RemovedRole = (x, c) => A(In(c, "ilread-removed", x)),
                AddedRole = (x, c) => A(In(c, "ilread-added", x)),
                Check = CheckIlread },
            new ClassRule { Name = "PINMOVE", RequireRemovedAnchor = true, RequireAddedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(Hex64Str(x), IsCallLike(x) && In(c, "pinmove-support", x)),
                AddedRole = (x, c) => A(In(c, "pinmove-const", x)),
                Check = CheckPinmove, PairCheck = CheckPinmove },
            // HELPER (review round 4): every argument of the helper call is compared position by position (a dictionary
            // lookup of a pin-table key is no longer accepted: no positional mapping exists before B5)
            new ClassRule { Name = "HELPER",
                RemovedRole = (x, c) => (IsLoad(x) && (FieldType(x) == "System.Type" || FieldType(x) == "HarmonyLib.Harmony")) || IsLdstr(x) || x.Op == "ldtoken" || IsTypeofCall(x) ||
                                        ((x.Op == "call" || x.Op == "callvirt") && c != null && c.HelperKeys.Contains(x.Operand)) ? Role.Anchor : Role.None,
                AddedRole = (x, c) => x.Op == "ldtoken" || IsTypeofCall(x) || IsLdstr(x) || ((x.Op == "call" || x.Op == "callvirt") && c != null && c.HelperKeys.Contains(x.Operand)) ||
                                      // M1 B5b (gap G-B5-2): the typed target argument of the pin-table form (PinTargetArgument),
                                      // a by-reference parameter type `typeof(T).MakeByRefType()` included (gap G-B5-1's form)
                                      (c != null && c.HelperPairs.Count > 0 && ((x.Op == "call" && Hub(c, x) == "target") || IsNewarr(x, "System.Type") || x.Op == "stelem.ref" || IsMakeByRefCall(x))) ? Role.Anchor : Role.None,
                Check = CheckHelper },
            // TRANSITIONAL (review round 4): each removed lookup pairs, in order, with the helper its transitional-pair row
            // names (PackParts.FindType -> TypeIfPresent; Assembly.GetType -> TypeAnyState), the arguments compared by role
            new ClassRule { Name = "TRANSITIONAL", RequireRemovedAnchor = true, RequireAddedAnchor = true, TieRemoved = true, TieAdded = true,
                RemovedRole = (x, c) => AS(IsCall(x) && c?.Rules != null && c.Rules.PairR("transitional-pair", MemberKey(x)),
                                           In(c, "find-support", x) || In(c, "transitional-support", x) || IsLdstr(x) || x.Op == "ldelem.ref" || x.Op == "castclass" || x.Op == "isinst"),
                AddedRole = (x, c) => AS(In(c, "transitional-added", x) && c.Rules.PairC("transitional-pair", MemberKey(x)), IsLdstr(x)),
                Check = (h, c) => c != null && c.M1Exit ? "TRANSITIONAL is forbidden with -M1Exit" : LdstrSubset(h) ?? Pairs(h, c, "transitional-pair"),
                PairCheck = (h, c) => c != null && c.M1Exit ? "TRANSITIONAL is forbidden with -M1Exit" : Pairs(h, c, "transitional-pair") },
        };

        /// <summary>Install classes that may explain one hunk together (adjacent statements merged by the LCS).</summary>
        public static readonly string[] UnionClasses = { "TARGET", "HOOK", "PIN", "PROXYV", "FIND", "NAME", "GATE", "PINMOVE", "TRANSITIONAL", "REFL" };

        /// <summary>Every class name G-PARITY knows (allowlist column 'classes').</summary>
        public static readonly string[] AllClasses = { "PIN", "PROXYV", "FIND", "REFL", "TARGET", "HOOK", "GATE", "ENTRY", "NAME", "BREADCRUMB", "COUNTER", "REPORT", "JITP",
            "CTX", "ILREAD", "PINMOVE", "DROP", "HELPER", "TRANSITIONAL", "MANUAL", "DERIVED" };

        public static ClassRule Rule(string name) => Rules.FirstOrDefault(r => r.Name == name);

        /// <summary>The class that explains a body hunk (single class first, then a pair of install classes), or null.
        /// Without reviewed rules (ctx.Rules) nothing is explained (review round 3: fail closed).</summary>
        public static string Classify(Hunk h, ClassContext ctx, out string why)
        {
            why = null;
            if (h.Kind == "branch") { why = "a matched branch targets another place"; return null; }
            if (h.Kind == "locals") { why = "a matched instruction uses another local variable than the mapping of the others"; return null; }
            if (ctx?.Rules == null) { why = "no reviewed rules (build/gates/parity-rules.tsv, build/hookhub-api.tsv)"; return null; }
            if (h.Kind.StartsWith("eh-", StringComparison.Ordinal)) return ClassifyEh(h, ctx, out why);
            var reasons = new List<string>();
            foreach (var r in Rules)
            {
                if (!h.Removed.All(x => r.AllowsRemoved(x, ctx)) || !h.Added.All(x => r.AllowsAdded(x, ctx))) continue;
                // a class must own at least one instruction of the hunk: a hunk of neutral instructions only (a changed
                // constant, a removed condition) is a behaviour change no class explains
                if (!h.Removed.Any(x => r.OwnsRemoved(x, ctx)) && !h.Added.Any(x => r.OwnsAdded(x, ctx))) continue;
                if (r.RequireRemovedAnchor && !r.HasRemovedAnchor(h, ctx)) { reasons.Add(r.Name + ": removes none of its anchors (build/gates/parity-rules.tsv)"); continue; }
                if (r.RequireAddedAnchor && !r.HasAddedAnchor(h, ctx)) { reasons.Add(r.Name + ": adds none of its anchors (build/gates/parity-rules.tsv, build/hookhub-api.tsv)"); continue; }
                var w = r.Check?.Invoke(h, ctx) ?? Structural(h, ctx, new[] { r });
                if (w == null) return r.Name;
                reasons.Add(r.Name + ": " + w);
            }
            for (int i = 0; i < UnionClasses.Length; i++)
                for (int j = i + 1; j < UnionClasses.Length; j++)
                {
                    var a = Rule(UnionClasses[i]); var b = Rule(UnionClasses[j]);
                    if (!h.Removed.All(x => a.AllowsRemoved(x, ctx) || b.AllowsRemoved(x, ctx)) || !h.Added.All(x => a.AllowsAdded(x, ctx) || b.AllowsAdded(x, ctx))) continue;
                    if (!a.Present(h, ctx) || !b.Present(h, ctx)) continue;
                    if (LdstrSubset(h) != null) continue;
                    // each class's own pair-safe checks (FIND/NAME typeof names, GATE member map, HOOK Harmony stores, ...)
                    var pw = a.PairCheck?.Invoke(h, ctx) ?? b.PairCheck?.Invoke(h, ctx);
                    if (pw != null) { reasons.Add(a.Name + "+" + b.Name + ": " + pw); continue; }
                    // member references that only REFL allows must name a removed ldstr
                    var names = new HashSet<string>(h.Removed.Select(IlParse.LdstrValue).Where(v => v != null), StringComparer.Ordinal);
                    bool reflOk = true;
                    foreach (var x in h.Added)
                    {
                        var other = a.Name == "REFL" ? b : b.Name == "REFL" ? a : null;
                        if (other == null) break;
                        if (!other.AllowsAdded(x, ctx) && !IsNeutral(x) && !names.Contains(Prop(IlParse.MemberName(x.Operand)))) reflOk = false;
                    }
                    if (!reflOk) continue;
                    if ((a.Name == "REFL" || b.Name == "REFL") && ReflDirection(h, ctx, x => (a.Name == "REFL" ? b : a).AllowsAdded(x, ctx)) != null) continue;
                    var sw = Structural(h, ctx, new[] { a, b });
                    if (sw != null) { reasons.Add(a.Name + "+" + b.Name + ": " + sw); continue; }
                    return a.Name + "+" + b.Name;
                }
            why = reasons.Count > 0 ? string.Join("; ", reasons) : "no class allows these instructions";
            return null;
        }

        /// <summary>Exception regions. A removed region takes the class of the hunk that removes all its instructions, and
        /// only a removal class (PIN, PROXYV) removes a region (review round 3); an added one is explained only as a
        /// breadcrumb finally.</summary>
        static string ClassifyEh(Hunk h, ClassContext ctx, out string why)
        {
            why = null;
            if (ctx == null || ctx.Diff == null) { why = "no alignment"; return null; }
            if (h.Kind == "eh-removed")
            {
                var e = h.REh;
                bool allRemoved = Enumerable.Range(e.TryStart, Math.Max(0, e.TryEnd - e.TryStart)).Concat(Enumerable.Range(e.HStart, Math.Max(0, e.HEnd - e.HStart)))
                    .All(i => i < ctx.Diff.MapR.Length && ctx.Diff.MapR[i] < 0);
                var owner = ctx.Diff.Hunks.FirstOrDefault(x => x.Kind == "body" && x.RStart <= e.TryStart && e.TryStart < x.REnd);
                if (allRemoved && owner?.Class != null && owner.Class.Split('+').Any(k => Rule(k)?.RemovalSinks == true)) return owner.Class;
                why = "a removed exception region whose instructions are not all removed by one explained hunk of a removal class (PIN, PROXYV)"; return null;
            }
            if (h.Kind == "eh-added")
            {
                var e = h.CEh;
                bool handlerAdded = Enumerable.Range(e.HStart, Math.Max(0, e.HEnd - e.HStart)).All(i => i < ctx.Diff.MapC.Length && ctx.Diff.MapC[i] < 0);
                bool crumb = ctx.C != null && ctx.C.Body.Any(x => IsCrumb(x, ctx));
                if (e.Kind == "Finally" && handlerAdded && crumb) return "BREADCRUMB";
                why = "an added exception region (only a breadcrumb finally is a plumbing class)"; return null;
            }
            why = "exception region changed"; return null;
        }

        // ------------------------------------------------------------------------- structural rules (M1 B1 review fixes)
        /// <summary>The install operation kind of an instruction (patch, unpatch, add, remove), or null: on R the listed
        /// hook-install members of parity-rules.tsv, on C the HookHub install members of hookhub-api.tsv (review round 3:
        /// one list; HookHub.Add is not an install the parts pass extracts, so it is none).</summary>
        static string InstallKind(IlInstr x, ClassContext c)
        {
            if (!IsCall(x) || c?.Rules == null) return null;
            var k = c.Rules.Extra("hook-install", MemberKey(x));
            if (k != null) return k;
            switch (Hub(c, x)) { case "install": return "patch"; case "uninstall": return "unpatch"; case "install-native": return "add"; case "uninstall-native": return "remove"; case "reverse": return "reverse"; }
            return null;
        }
        static readonly string[] InstallKinds = { "patch", "unpatch", "add", "remove", "reverse" };
        public static string InstallKindOf(IlInstr x, ClassContext c) => InstallKind(x, c);
        public static string HubRoleOf(ClassContext c, IlInstr x) => Hub(c, x);
        static readonly Regex SinkOp = new Regex(@"^(pop|stloc(\.[0-3]|\.s)?|starg(\.s)?)$", RegexOptions.CultureInvariant);

        static bool IsCall(IlInstr x) => x.Op == "call" || x.Op == "callvirt" || x.Op == "newobj";
        static bool IsCondBranch(IlInstr x) => x.Targets != null && IlParse.Flow(x.Op) == FlowControl.Cond_Branch;

        /// <summary>The checks every explained body hunk passes on top of its class lists and Check: install and lookup
        /// balance, the neutral-instruction rule, the tie of support instructions to an anchor, branch targets and the
        /// ModuleId arguments.</summary>
        static string Structural(Hunk h, ClassContext ctx, ClassRule[] rules)
        {
            var w = InstallBalance(h, ctx);
            if (w == null && rules.Any(r => r.Name == "HOOK")) w = InstallArguments(h, ctx);
            if (w == null && rules.Any(r => r.Name == "TARGET" || r.Name == "HOOK")) w = LookupBalance(h, ctx);
            if (w == null && rules.All(r => r.NeutralRule)) w = NeutralRule(h, ctx, rules);
            if (w == null) w = TieCheck(h, ctx, rules);
            // M1 B3 fixes round 2: a converted DCCM file pin check keeps its branch over the kept failure block, so its added
            // branch goes where the removed one went (CheckFilePin pairs the two; the general rule, not the removal rule)
            if (w == null) w = BranchTargets(h, ctx, rules.Length == 1 && rules[0].Name == "BREADCRUMB", rules.Any(r => r.RemovalSinks) && !h.Added.Any(x => In(ctx, "pin-file-added", x)));
            // M1 B9 fixes round 1: a class that keeps each branch keeps each pair's target (a swap of two kept targets)
            if (w == null && rules.All(r => r.NeutralRule) && !rules.Any(r => r.RemovalSinks)) w = KeptBranchPairs(h, ctx);
            if (w == null) w = ModuleIdArguments(h, ctx);
            if (w == null) w = CompareOps(h);
            return w;
        }

        /// <summary>Review round 4 (finding "FIND explains an inverted type test"): a comparison the hunk adds
        /// (op_Equality, op_Inequality, Equals) replaces a removed comparison of the same name; no class turns == into
        /// != (a fixed list of three operator names, not a pattern).</summary>
        static readonly string[] Comparisons = { "op_Equality", "op_Inequality", "Equals" };
        public static string CompareOps(Hunk h)
        {
            foreach (var n in Comparisons)
            {
                int r = h.Removed.Count(x => IsCall(x) && IlParse.MemberName(x.Operand) == n), a = h.Added.Count(x => IsCall(x) && IlParse.MemberName(x.Operand) == n);
                if (a > r) return "adds " + (a - r) + " " + n + " comparison(s) that the hunk does not remove (a converted comparison keeps its operator)";
            }
            return null;
        }

        /// <summary>Per kind (patch, unpatch, native add, native remove) the hunk removes as many install operations as it
        /// adds: a dropped or an extra install is no conversion (a MANUAL row, or DROP for a deleted file).</summary>
        public static string InstallBalance(Hunk h, ClassContext ctx)
        {
            foreach (var kind in InstallKinds)
            {
                int r = h.Removed.Count(x => InstallKind(x, ctx) == kind), c = h.Added.Count(x => InstallKind(x, ctx) == kind);
                if (r != c) return "removes " + r + " and adds " + c + " " + kind + " install operation(s); HOOK converts each install one to one";
            }
            return null;
        }

        /// <summary>Review round 3 ("support instructions ride along"): every non-neutral instruction a class owns but that
        /// is not one of its anchors must be tied, on its side of the hunk, to an anchor of that class: it feeds a tied
        /// instruction (an argument), it consumes a tied value, it uses a local that a tied instruction of the hunk also
        /// uses, or - removal classes, removed side - it lies in the block that a tied forward condition guards (the
        /// failure block of a pin check), and a condition is tied when it jumps where a tied condition jumps or into its
        /// block (`a || b` guarding one failure block). So File.Exists, IsNullOrEmpty, ret or throw belong to a removed pin
        /// check only when a real pin (an anchor) decides it.</summary>
        public static string TieCheck(Hunk h, ClassContext ctx, ClassRule[] rules)
        {
            foreach (var removed in new[] { true, false })
            {
                var side = removed ? h.Removed : h.Added;
                var flow = removed ? ctx?.RFlow : ctx?.CFlow;
                var tied = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
                foreach (var r in rules)
                    if (removed ? r.TieRemoved : r.TieAdded) tied[r.Name] = Tied(side, flow, x => (removed ? r.RemovedRole(x, ctx) : r.AddedRole(x, ctx)) == Role.Anchor, removed && r.RemovalSinks);
                foreach (var x in side)
                {
                    if (IsNeutral(x)) continue;
                    var owners = rules.Where(r => removed ? r.OwnsRemoved(x, ctx) : r.OwnsAdded(x, ctx)).ToList();
                    if (owners.Count == 0) continue;
                    if (owners.Any(r => !(removed ? r.TieRemoved : r.TieAdded))) continue;
                    if (owners.Any(r => tied[r.Name].Contains(x.Index))) continue;
                    return (removed ? "removed" : "added") + " '" + x.Indexed + "' is not tied to an anchor of " + string.Join("/", owners.Select(r => r.Name)) +
                           " (not an argument or a result of one, not in the block a tied condition guards)" + (flow == null || !flow.Ok ? " (stack flow not followed)" : "");
                }
            }
            return null;
        }

        static HashSet<int> Tied(List<IlInstr> side, StackFlow flow, Func<IlInstr, bool> isAnchor, bool regions)
        {
            var T = new HashSet<int>(side.Where(isAnchor).Select(x => x.Index));
            if (flow == null || !flow.Ok) return T;
            bool InRegion(int i) => side.Any(b => T.Contains(b.Index) && IsCondBranch(b) && b.Targets.Any(t => t > b.Index && b.Index < i && i < t));
            // review round 4 (finding "PIN/PROXYV drop a non-pin disjunct"): a condition and its operands are tied only by
            // the stack flow (pin material itself, or fed by it), never because they lie in or jump into a failure block:
            // `if (Sha256(p) != HEX || _kill) return;` no longer takes the kill switch along
            var feeds = new Dictionary<int, bool>();
            bool FeedsCondition(int i, int depth)
            {
                if (feeds.TryGetValue(i, out var v)) return v;
                feeds[i] = false;
                bool r = depth < 64 && i < flow.Consumers.Length && flow.Consumers[i].Any(k => k >= 0 && k < flow.Consumers.Length &&
                    ((side.Any(s => s.Index == k) && IsCondBranch(side.First(s => s.Index == k))) || FeedsCondition(k, depth + 1)));
                feeds[i] = r;
                return r;
            }
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var x in side)
                {
                    if (T.Contains(x.Index)) continue;
                    int i = x.Index;
                    bool t = (i < flow.Consumers.Length && flow.Consumers[i].Any(T.Contains) && !(regions && IsCondBranch(x)))
                          || (i < flow.Popped.Length && flow.Popped[i].Any(set => set.Any(p => p >= 0 && T.Contains(p))))
                          || (x.Local >= 0 && side.Any(y => y.Local == x.Local && y.Index != i && T.Contains(y.Index)))
                          || (regions && !IsCondBranch(x) && !FeedsCondition(i, 0) && InRegion(i))
                          // M1 B2c: a prefix (volatile., ...) belongs to the instruction it prefixes
                          || (x.Op.EndsWith(".", StringComparison.Ordinal) && T.Contains(i + 1) && side.Any(y => y.Index == i + 1));
                    if (t) { T.Add(i); changed = true; }
                }
            }
            return T;
        }

        /// <summary>Review round 3 (HOOK nulled the part's Harmony): a store of a Harmony field is plumbing only when the
        /// hunk removes the same store (the LCS split a statement around it).</summary>
        static string PairedHarmonyStores(Hunk h)
        {
            var r = h.Removed.Where(x => IsStore(x) && HarmonyField(x)).Select(x => x.Text).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var c = h.Added.Where(x => IsStore(x) && HarmonyField(x)).Select(x => x.Text).OrderBy(s => s, StringComparer.Ordinal).ToList();
            return r.SequenceEqual(c, StringComparer.Ordinal) ? null : "a store of a Harmony field is added or removed (" + string.Join(", ", c.Concat(r)) + ")";
        }

        // ------------------------------------------------------------- argument expressions (M1 B1 review round 2)
        /// <summary>The HarmonyMethod parameters of Harmony.Patch and HookHub.Patch, in order (Harmony's fifth,
        /// ilmanipulator, has no HookHub counterpart and must be null).</summary>
        static readonly string[] PatchSlots = { "prefix", "postfix", "transpiler", "finalizer" };

        /// <summary>The producer sets of a call's popped values (receiver first for an instance call, then the parameters
        /// in order) and the receiver count (0 or 1); null when the stack flow is not known.</summary>
        static List<HashSet<int>> CallArgs(StackFlow flow, IlInstr call, out int receiver)
        {
            receiver = 0;
            if (flow == null || !flow.Ok || call.Index < 0 || call.Index >= flow.Popped.Length) return null;
            var popped = flow.Popped[call.Index];
            receiver = popped.Count - IlParse.ParamTypes(call.Operand).Count;
            return receiver < 0 || receiver > 1 ? null : popped;
        }
        /// <summary>The n-th argument of the given parameter type (null when there is none).</summary>
        static HashSet<int> ArgOfType(List<HashSet<int>> args, int receiver, IlInstr call, string type, int n)
        {
            var ps = IlParse.ParamTypes(call.Operand);
            int seen = 0;
            for (int i = 0; i < ps.Count; i++) if (ps[i] == type && seen++ == n) return args[receiver + i];
            return null;
        }
        /// <summary>The instructions whose values flow into a producer set (the producers and, recursively, what they pop),
        /// in body order; null when a producer is not known.</summary>
        static List<IlInstr> ArgTree(StackFlow flow, IList<IlInstr> body, HashSet<int> producers)
        {
            if (flow == null || !flow.Ok || body == null || producers == null || producers.Count == 0) return null;
            var seen = new SortedSet<int>(); var todo = new Stack<int>();
            foreach (var p in producers) { if (p < 0 || p >= body.Count) return null; if (seen.Add(p)) todo.Push(p); }
            while (todo.Count > 0)
            {
                int i = todo.Pop();
                foreach (var set in flow.Popped[i]) foreach (var p in set) { if (p < 0) return null; if (seen.Add(p)) todo.Push(p); }
                if (seen.Count > 4096) return null;
            }
            return seen.Select(i => body[i]).ToList();
        }
        static bool IsNullTree(List<IlInstr> t) => t.Count == 1 && t[0].Op == "ldnull";
        /// <summary>The indices of an argument expression (the producers and what they pop, recursively); null when a producer
        /// is not known (ParityGate.ArgTreeOf, for the compared sets of review round 5).</summary>
        static HashSet<int> ArgTreeOf(StackFlow flow, IList<IlInstr> body, HashSet<int> producers)
        {
            if (flow == null || !flow.Ok || producers == null || producers.Count == 0 || producers.Any(p => p < 0)) return null;
            var seen = new HashSet<int>(producers); var todo = new Stack<int>(producers);
            while (todo.Count > 0)
                foreach (var set in flow.Popped[todo.Pop()]) foreach (var p in set) { if (p < 0) return null; if (seen.Add(p)) todo.Push(p); }
            return seen;
        }
        /// <summary>An argument expression as text: branch targets dropped, locals through the R->C mapping of the matched
        /// instructions (a local neither side maps keeps its own number on both sides).</summary>
        static string Canon(List<IlInstr> tree, ClassContext ctx, bool r)
        {
            var sb = new StringBuilder();
            foreach (var x in tree)
            {
                if (x.Local >= 0)
                {
                    var d = ctx?.Diff;
                    string id = r ? (d != null && d.LocalR2C.TryGetValue(x.Local, out var c) ? "c" + c : "u" + x.Local)
                                  : (d != null && d.LocalC2R.ContainsKey(x.Local) ? "c" + x.Local : "u" + x.Local);
                    sb.Append(x.Text).Append(' ').Append(id);
                }
                else sb.Append(x.Targets != null ? x.Op : x.Text);
                sb.Append('\n');
            }
            return sb.ToString();
        }
        /// <summary>Review round 5: the instruction sets an install pair's argument check compared (R side, C side); only a
        /// hunk inside them can take the pair's class (ArgumentHunks).</summary>
        public sealed class Compared { public readonly HashSet<int> R = new HashSet<int>(), C = new HashSet<int>(); }
        static void Note(Compared k, List<IlInstr> rt, List<IlInstr> ct)
        {
            if (k == null) return;
            if (rt != null) foreach (var x in rt) k.R.Add(x.Index);
            if (ct != null) foreach (var x in ct) k.C.Add(x.Index);
        }

        /// <summary>One argument of an install on both sides: null on both or on neither; otherwise the same expression
        /// (Canon: constants by value, strings, members, locals through the mapping). Review round 5 (finding "changed
        /// constants inside a computed install argument are explained again"; round-1 "Coalesce absorbs a changed
        /// constant"): a computed argument is accepted otherwise ONLY as the listed designator conversion of its slot's role:
        /// role "target" = a target lookup (typeof(T).GetMethod(name[, flags][, types]), GetConstructor, GetProperty +
        /// getter) -> a HookHub target designator of the same kind, name, declaring type and parameter types
        /// (TargetConversion); role "event" = typeof(T).GetEvent(name) -> HookHub.Event(typeof(T), name)
        /// (EventConversion). (A HarmonyMethod slot whose C side is a patch designator is PatchSpecs' business.) Anything
        /// else is another expression. An absent side (no such parameter) counts as null. The compared instructions go to
        /// the collector k.</summary>
        static string SameArgument(HashSet<int> rs, HashSet<int> cs, ClassContext ctx, string what, string slot, string role = null, Compared k = null)
        {
            var rt = rs == null ? null : ArgTree(ctx.RFlow, ctx.R.Body, rs);
            var ct = cs == null ? null : ArgTree(ctx.CFlow, ctx.C.Body, cs);
            if ((rs != null && rt == null) || (cs != null && ct == null)) return what + " cannot be traced";
            bool rn = rt == null || IsNullTree(rt), cn = ct == null || IsNullTree(ct);
            if (rn != cn) return what + " is null on one side only (" + (rn ? "added" : "dropped") + ")";
            if (rn) { Note(k, rt, ct); return null; }
            if (Canon(rt, ctx, true) == Canon(ct, ctx, false)) { Note(k, rt, ct); return null; }
            var cRoot = cs != null && cs.Count == 1 && cs.First() >= 0 ? ctx.C.Body[cs.First()] : null;
            var rRoot = rs != null && rs.Count == 1 && rs.First() >= 0 ? ctx.R.Body[rs.First()] : null;
            if (role == "target" && cRoot != null && rRoot != null && Hub(ctx, cRoot) == "target")
            {
                var w = TargetConversion(rRoot, cRoot, ctx);
                if (w != null) return what + ": " + w;
                Note(k, rt, ct); return null;
            }
            if (role == "event" && cRoot != null && rRoot != null && Hub(ctx, cRoot) == "event")
            {
                var w = EventConversion(rRoot, cRoot, ctx);
                if (w != null) return what + ": " + w;
                Note(k, rt, ct); return null;
            }
            return what + " is another expression (a computed argument converts only as the HookHub designator of its slot's role: " +
                   (role ?? "none for this slot") + "; otherwise it stays the same expression, constants included)";
        }

        /// <summary>Review round 5: a target lookup of R (the root of the argument: a target-lookup row, or a getter/setter
        /// target-support call on a property lookup) and the HookHub target designator of C take the same member: the same
        /// kind, the same member name, the same declaring type (typeof(T) on both sides, or the same expression), and the same
        /// parameter types in order (the lookup's Type[] and the designator's params Type[]; none = none).</summary>
        static string TargetConversion(IlInstr rRoot, IlInstr d, ClassContext ctx)
        {
            var l = rRoot;
            if (!In(ctx, "target-lookup", l))
            {
                // a getter/setter of a property lookup: `typeof(T).GetProperty(n).GetGetMethod(true)`
                var ra = CallArgs(ctx.RFlow, l, out int rr);
                var recv = ra != null && rr == 1 ? Single(ctx.R.Body, ra[0]) : null;
                if (!In(ctx, "target-support", l) || recv == null || !In(ctx, "target-lookup", recv)) return "'" + rRoot.Indexed + "' is no target lookup (target-lookup rows)";
                l = recv;
            }
            string lk = LookupKind(l, ctx), dk = DesignatorKind(d);
            if (!(lk == dk || (lk == "property" && (dk == "getter" || dk == "setter")))) return "the " + lk + " lookup '" + l.Indexed + "' becomes HookHub." + IlParse.MemberName(d.Operand) + " (another kind)";
            var w = SameLookupName(l, d, ctx);
            if (w != null) return w;
            // the declaring type: typeof on both sides with the same token, or the same expression
            var la = CallArgs(ctx.RFlow, l, out int lr); var da = CallArgs(ctx.CFlow, d, out int dr);
            if (la == null || da == null) return "the lookup or the designator cannot be traced";
            var lps = IlParse.ParamTypes(l.Operand); var dps = IlParse.ParamTypes(d.Operand);
            HashSet<int> rType = IlParse.Owner(l.Operand) == "System.Type" ? (lr == 1 ? la[0] : null) : ArgOfType(la, lr, l, "System.Type", 0);
            var dTypeAt = Enumerable.Range(0, dps.Count).Where(i => dps[i] == "System.Type").ToList();
            var dm = IlParse.MemberName(d.Operand);
            if (rType == null || dTypeAt.Count == 0) return "the declaring type of '" + l.Indexed + "' or '" + d.Indexed + "' cannot be traced";
            // Explicit(iface, name, impl): the lookup's type is the implementing type (the last Type parameter)
            var cType = da[dr + (dm == "Explicit" ? dTypeAt[dTypeAt.Count - 1] : dTypeAt[0])];
            string rTok = TypeTokenOf(ctx.RFlow, ctx.R.Body, rType) ?? BoundTargetType(ctx, rType), cTok = TypeTokenOf(ctx.CFlow, ctx.C.Body, cType);
            if (rTok != null || cTok != null)
            { if (rTok != cTok) return "the lookup '" + l.Indexed + "' looks in " + (rTok ?? "a computed type") + ", the designator '" + d.Indexed + "' names " + (cTok ?? "a computed type"); }
            else
            {
                var w2 = SameExpressionTrees(ArgTree(ctx.RFlow, ctx.R.Body, rType), ArgTree(ctx.CFlow, ctx.C.Body, cType), ctx, "the declaring type");
                if (w2 != null) return w2;
            }
            // the parameter types, in order
            var rTypes = TypeArrayArg(ctx.RFlow, ctx.R.Body, la, lr, lps, l.Index); var cTypes = TypeArrayArg(ctx.CFlow, ctx.C.Body, da, dr, dps, d.Index);
            if (rTypes == null || cTypes == null) return "the parameter types of '" + l.Indexed + "' or '" + d.Indexed + "' are not a constant typeof array";
            if (rTypes != cTypes) return "the lookup '" + l.Indexed + "' takes the parameter types (" + rTypes + "), the designator '" + d.Indexed + "' (" + cTypes + ")";
            return null;
        }
        /// <summary>M1 B10a: the type a TARGET binding of parity-sigmap.tsv names for the R lookup's receiver when that receiver
        /// is one `ldsfld` of a bound run-time Type field (ClassContext.TargetTypes); null otherwise (fail closed: any other
        /// expression, or a field without a row, stays a computed type).</summary>
        static string BoundTargetType(ClassContext ctx, HashSet<int> set)
        {
            if (ctx?.TargetTypes == null || ctx.TargetTypes.Count == 0 || ctx.R == null) return null;
            var x = Single(ctx.R.Body, set);
            return x != null && x.Op == "ldsfld" && ctx.TargetTypes.TryGetValue(x.Operand, out var bound) ? bound : null;
        }
        /// <summary>The Type[] argument of a call as the ordered type tokens joined by ',' ("" when the call has no Type[]
        /// parameter, passes null, Type.EmptyTypes or an empty array); null when it is not a constant typeof array.</summary>
        static string TypeArrayArg(StackFlow flow, IList<IlInstr> body, List<HashSet<int>> args, int recv, List<string> ps, int outer)
        {
            int at = ps.IndexOf("System.Type[]");
            if (at < 0) return "";
            var x = Single(body, args[recv + at]);
            if (x == null) return null;
            if (x.Op == "ldnull" || (x.Op == "ldsfld" && MemberKey(x) == "System.Type::EmptyTypes") || IsArrayEmptyOfType(x)) return "";
            var dups = new List<int>(); int i = x.Index;
            while (body[i].Op == "dup") { dups.Add(i); var pp = flow.Popped[i]; if (pp.Count != 1 || pp[0].Count != 1 || pp[0].First() < 0) return null; i = pp[0].First(); }
            if (body[i].Op != "newarr" || body[i].Operand != "System.Type") return null;
            var items = new SortedDictionary<long, string>();
            foreach (var dp in dups)
                foreach (var k in flow.Consumers[dp])
                {
                    if (k == outer || dups.Contains(k)) continue;
                    if (body[k].Op != "stelem.ref" || flow.Popped[k].Count != 3) return null;
                    var iv = Single(body, flow.Popped[k][1]); var idx = iv == null ? null : IlParse.LdcValue(iv);
                    var tok = ArgTypeToken(flow, body, flow.Popped[k][2], true);
                    if (idx == null || tok == null) return null;
                    items[idx.Value] = tok;
                }
            for (long n = 0; n < items.Count; n++) if (!items.ContainsKey(n)) return null;
            var joined = string.Join(",", items.Values);
            // M1 B3c (gap G-B3-9): typeof(void) as the one type is HookHub's name of the parameterless overload, the same
            // lookup as SRC's Type.EmptyTypes
            return joined == "System.Void" || joined == "Void" ? "" : joined;
        }
        /// <summary>Review round 5: `typeof(T).GetEvent(name[, flags])` -> `HookHub.Event(typeof(T), name)`: the same type
        /// token (or the same expression) and the same name.</summary>
        static string EventConversion(IlInstr r, IlInstr d, ClassContext ctx)
        {
            if (MemberKey(r) != "System.Type::GetEvent") return "'" + r.Indexed + "' is no Type.GetEvent lookup";
            var ra = CallArgs(ctx.RFlow, r, out int rr); var da = CallArgs(ctx.CFlow, d, out int dr);
            var dps = IlParse.ParamTypes(d.Operand);
            if (ra == null || da == null || rr != 1 || dr != 0 || dps.Count != 2 || dps[0] != "System.Type" || dps[1] != "String") return "the event lookup or HookHub.Event cannot be traced";
            // review round 7: the declaring type is typeof(T), or the GameProxy hook type a name-string row names
            // (`X.Assembly.GetType("dc.pr.Hook_Level", true)` -> typeof(dc.pr.Hook_Level), D-M1-05 / infra.md:899-904).
            // M1 B3a (gap G-B3-1, round-8 finding R8-1): a name lookup is read as its type on the R side only. The C side
            // either names the type by typeof(T) (the conversion), or keeps an expression that must equal R's in full: the
            // receiver of a kept Assembly.GetType (which assembly is searched), the name and every other argument. Before,
            // NamedTypeOf read the C side too and ignored the receiver, so `typeof(ModEntry).Assembly.GetType("dc.pr.Hook_Game",
            // true)` (TwinCells.dll: a TypeLoadException at install) and `Type.GetType("dc.pr.Hook_Game")` passed.
            string rTok = NamedTypeOf(ctx.RFlow, ctx.R.Body, ra[0], ctx), cTok = TypeTokenOf(ctx.CFlow, ctx.C.Body, da[0]);
            if (cTok != null) { if (rTok != cTok) return "the event lookup looks in " + (rTok ?? "a computed type") + ", HookHub.Event names " + cTok; }
            else { var w = SameExpressionTrees(ArgTree(ctx.RFlow, ctx.R.Body, ra[0]), ArgTree(ctx.CFlow, ctx.C.Body, da[0]), ctx, "the event's type (a kept lookup stays the same expression, receiver included)"); if (w != null) return w; }
            var rn = NameArg(ctx.RFlow, ctx.R.Body, r, ctx, true); var cn = NameArg(ctx.CFlow, ctx.C.Body, d, ctx, false);
            if (rn == null || cn == null) return "the event name cannot be traced";
            return rn == cn ? null : "the event lookup names " + rn.Substring(2).Trim() + ", HookHub.Event names " + cn.Substring(2).Trim();
        }
        /// <summary>Review round 7: the type an argument names: typeof(T) -> T; `Assembly.GetType(name[, c..])` or
        /// `Type.GetType(name[, c..])` (name-lookup rows) whose name is a constant string with a name-string row and whose
        /// other arguments are constants -> the type that name looks up (TypeNameOfString); null otherwise (a computed type
        /// is compared as an expression). M1 B3a (gap G-B3-1): applied to the R side only (Alpha2's lookup worked in its
        /// assembly); the C side of a conversion is typeof(T) or R's whole expression.</summary>
        static string NamedTypeOf(StackFlow flow, IList<IlInstr> body, HashSet<int> set, ClassContext ctx)
        {
            var tok = TypeTokenOf(flow, body, set);
            if (tok != null) return tok;
            var g = Single(body, set);
            if (g == null || !IsCall(g) || !In(ctx, "name-lookup", g)) return null;
            var a = CallArgs(flow, g, out int recv);
            var ps = IlParse.ParamTypes(g.Operand);
            if (a == null || ps.Count == 0 || ps[0] != "String") return null;
            for (int k = 1; k < ps.Count; k++) { var x = Single(body, a[recv + k]); if (x == null || !IlParse.LdcValue(x).HasValue) return null; }
            var name = ConstString(body, a[recv]);
            return name != null && ctx.Rules.Has("name-string", name) ? TypeNameOfString(name) : null;
        }

        /// <summary>Review round 2 (finding "HOOK explains a conversion that swaps HarmonyMethod positions", a regression of
        /// B1R-5): each removed Harmony.Patch and the HookHub.Patch it becomes (in order within the hunk) take the same
        /// arguments position by position: Harmony's receiver = HookHub's Harmony argument, the target, then prefix,
        /// postfix, transpiler, finalizer (Harmony's ilmanipulator must be null); the ModuleId is ModuleIdArguments'
        /// business. A native add: EventInfo.AddEventHandler(null, handler) on an event and HookHub.AddEvent get the same
        /// handler and the same event. Unpatch and remove have no positional form yet (HookHub's signatures arrive with
        /// B3).</summary>
        public static string InstallArguments(Hunk h, ClassContext ctx)
        {
            if (ctx?.R == null || ctx.C == null) return null;
            // review round 4 (finding "HOOK accepts changed arguments of uninstalls"): every kind has a positional form
            foreach (var kind in InstallKinds)
            {
                var rem = h.Removed.Where(x => InstallKind(x, ctx) == kind).ToList();
                var add = h.Added.Where(x => InstallKind(x, ctx) == kind).ToList();
                for (int k = 0; k < Math.Min(rem.Count, add.Count); k++)
                {
                    var w = PairArguments(kind, rem[k], add[k], ctx, null);
                    if (w != null) return w;
                }
            }
            return null;
        }
        /// <summary>The positional argument check of one install pair of a kind, with the compared instructions collected in
        /// k (review round 5: ArgumentHunks attaches only hunks inside them).</summary>
        static string PairArguments(string kind, IlInstr r, IlInstr c, ClassContext ctx, Compared k) =>
            kind == "patch" ? PatchArguments(r, c, ctx, k) : kind == "add" ? AddArguments(r, c, ctx, k) : kind == "unpatch" ? UnpatchArguments(r, c, ctx, k) :
            kind == "reverse" ? ReverseArguments(r, c, ctx, k) : RemoveArguments(r, c, ctx, k);
        /// <summary>M1 B3a (gap G-B3-8): Harmony.ReversePatch(original, new HarmonyMethod(standin)[, null[, null]]) ->
        /// HookHub.ReversePatch(ModuleId, original, HookHub.Method(typeof(T), name)): the original is the same expression or
        /// its target-designator conversion (TargetConversion); the stand-in is the same method: R's HarmonyMethod built from
        /// typeof(T).GetMethod(name[, flags]) or (typeof(T), name), with no priority/before/after (RPatchSpec), and C's
        /// HookHub.Method designator with the same type token and name and no argument types; R's transpiler and ilmanipulator
        /// are null. The ModuleId is ModuleIdArguments' business.</summary>
        static string ReverseArguments(IlInstr r, IlInstr c, ClassContext ctx, Compared kc = null)
        {
            string at = "'" + r.Indexed + "' -> '" + c.Indexed + "'";
            if (MemberKey(r) != "HarmonyLib.Harmony::ReversePatch" || Hub(ctx, c) != "reverse") return at + ": only Harmony.ReversePatch -> HookHub.ReversePatch has a positional form";
            var rp = IlParse.ParamTypes(r.Operand); var cp = IlParse.ParamTypes(c.Operand);
            if (rp.Count < 2 || rp[0] != "System.Reflection.MethodBase" || rp[1] != "HarmonyLib.HarmonyMethod" || rp.Skip(2).Any(p => p != "System.Reflection.MethodInfo"))
                return at + ": Harmony.ReversePatch(" + string.Join(",", rp) + ") has no traced form";
            if (cp.Count != 3 || cp[0] != "TwinCells.Platform.ModuleId" || cp[1] != "System.Reflection.MethodBase" || cp[2] != "System.Reflection.MethodBase")
                return at + ": HookHub.ReversePatch(" + string.Join(",", cp) + ") is not (ModuleId,MethodBase,MethodBase)";
            var ra = CallArgs(ctx.RFlow, r, out int rr); var ca = CallArgs(ctx.CFlow, c, out int cr);
            if (ra == null || ca == null || rr != 0 || cr != 0) return at + ": the reverse-patch arguments cannot be traced";
            var w = SameArgument(ra[0], ca[1], ctx, "the original", null, "target", kc);
            if (w != null) return at + ": " + w;
            for (int k = 2; k < rp.Count; k++)
            {
                var t = ArgTree(ctx.RFlow, ctx.R.Body, ra[k]);
                if (t == null || !IsNullTree(t)) return at + ": Harmony.ReversePatch argument " + (k + 1) + " (" + rp[k] + ") is not null (no HookHub form)";
                if (kc != null) Note(kc, t, null);
            }
            if (ra[1] == null || ra[1].Count != 1 || ra[1].First() < 0) return at + ": the stand-in cannot be traced";
            var spec = RPatchSpec(ra[1].First(), ctx, out var why, r.Index);
            if (spec == null) return at + ": the stand-in: " + why;
            if (spec.Priority != -1 || spec.Before.Length > 0 || spec.After.Length > 0) return at + ": the stand-in HarmonyMethod sets priority/before/after (" + spec + "); HookHub.ReversePatch takes none";
            var d = Single(ctx.C.Body, ca[2]);
            if (d == null || Hub(ctx, d) != "target" || IlParse.MemberName(d.Operand) != "Method") return at + ": the stand-in is not HookHub.Method(typeof(T), name)";
            var da = CallArgs(ctx.CFlow, d, out int dr); var dps = IlParse.ParamTypes(d.Operand);
            if (da == null || dr != 0 || dps.Count != 3 || dps[0] != "System.Type" || dps[1] != "String" || dps[2] != "System.Type[]") return at + ": the stand-in designator cannot be traced";
            string cType = TypeTokenOf(ctx.CFlow, ctx.C.Body, da[0]), cName = ConstString(ctx.C.Body, da[1]);
            var cTypes = TypeArrayArg(ctx.CFlow, ctx.C.Body, da, dr, dps, d.Index);
            if (cType == null || cName == null || cTypes != "") return at + ": the stand-in designator must be HookHub.Method(typeof(T), name) with no argument types";
            if (cType != spec.Type || cName != spec.Name) return at + ": the stand-in is " + spec.Type + "::" + spec.Name + " in R and " + cType + "::" + cName + " in C";
            if (kc != null)
            {
                var rsub = ArgTreeOf(ctx.RFlow, ctx.R.Body, ra[1]); var csub = ArgTreeOf(ctx.CFlow, ctx.C.Body, ca[2]);
                if (rsub != null) kc.R.UnionWith(rsub);
                if (csub != null) kc.C.UnionWith(csub);
            }
            return null;
        }
        /// <summary>Review round 5: the instructions the owner's argument check compared for one HOOK install pair (null when
        /// the check fails).</summary>
        public static Compared InstallPairCompared(IlInstr r, IlInstr c, ClassContext ctx)
        {
            var kind = InstallKind(r, ctx);
            if (kind == null || InstallKind(c, ctx) != kind) return null;
            var k = new Compared();
            if (PairArguments(kind, r, c, ctx, k) != null) return null;
            k.R.Add(r.Index); k.C.Add(c.Index);
            return k;
        }
        /// <summary>Review round 4: Harmony.Unpatch(...) / UnpatchSelf() -> HookHub.Unpatch(ModuleId, Harmony, the same
        /// parameters): the C overload is the R signature with the ModuleId and the Harmony instance in front (so UnpatchSelf
        /// pairs only with Unpatch(id, h), and Unpatch(target, patch) only with Unpatch(id, h, target, patch)), the receiver
        /// is the Harmony argument and every other argument is the same expression (constants by value, locals through the
        /// mapping). A HookHub overload of another shape has no positional form (fail closed until B3 defines HookHub's
        /// signatures; B3 keeps this shape or adds a reviewed form).</summary>
        static string UnpatchArguments(IlInstr r, IlInstr c, ClassContext ctx, Compared kc = null)
        {
            string at = "'" + r.Indexed + "' -> '" + c.Indexed + "'";
            var rk = MemberKey(r);
            if ((rk != "HarmonyLib.Harmony::Unpatch" && rk != "HarmonyLib.Harmony::UnpatchSelf") || Hub(ctx, c) != "uninstall") return at + ": only Harmony.Unpatch/UnpatchSelf -> HookHub.Unpatch has a positional form";
            var rp = IlParse.ParamTypes(r.Operand); var cp = IlParse.ParamTypes(c.Operand);
            if (cp.Count != rp.Count + 2 || cp[0] != "TwinCells.Platform.ModuleId" || cp[1] != "HarmonyLib.Harmony" || !cp.Skip(2).SequenceEqual(rp, StringComparer.Ordinal))
                return at + ": HookHub.Unpatch(" + string.Join(",", cp) + ") is not (ModuleId,Harmony" + string.Concat(rp.Select(p => "," + p)) + "): the uninstall keeps every argument of " + rk;
            var ra = CallArgs(ctx.RFlow, r, out int rr); var ca = CallArgs(ctx.CFlow, c, out int cr);
            if (ra == null || ca == null || rr != 1 || cr != 0) return at + ": the uninstall arguments cannot be traced";
            var w = SameArgument(ra[0], ca[1], ctx, "the Harmony instance", null, null, kc);
            // review round 5: a MethodBase argument (the target) may become a HookHub target designator; every other argument
            // stays the same expression
            for (int k = 0; w == null && k < rp.Count; k++)
                w = SameArgument(ra[1 + k], ca[2 + k], ctx, "argument " + (k + 1) + " (" + rp[k] + ")", null, rp[k] == "System.Reflection.MethodBase" ? "target" : null, kc);
            return w == null ? null : at + ": " + w;
        }
        /// <summary>Review round 4: EventInfo.RemoveEventHandler(null, handler) on an event -> HookHub.Remove(ModuleId,
        /// EventInfo, Delegate): the same event, a null target, the same handler.</summary>
        static string RemoveArguments(IlInstr r, IlInstr c, ClassContext ctx, Compared kc = null)
        {
            string at = "'" + r.Indexed + "' -> '" + c.Indexed + "'";
            if (MemberKey(r) != "System.Reflection.EventInfo::RemoveEventHandler" || Hub(ctx, c) != "uninstall-native") return at + ": only EventInfo.RemoveEventHandler -> HookHub.Remove has a positional form";
            var cp = IlParse.ParamTypes(c.Operand);
            if (cp.Count != 3 || cp[0] != "TwinCells.Platform.ModuleId" || cp[1] != "System.Reflection.EventInfo" || cp[2] != "System.Delegate")
                return at + ": HookHub.Remove(" + string.Join(",", cp) + ") is not (ModuleId,EventInfo,Delegate)";
            var ra = CallArgs(ctx.RFlow, r, out int rr); var ca = CallArgs(ctx.CFlow, c, out int cr);
            if (ra == null || ca == null || rr != 1 || ra.Count != 3 || cr != 0) return at + ": the uninstall arguments cannot be traced";
            var w = SameArgument(ra[1], null, ctx, "the event target", null, null, kc) ?? SameArgument(ra[0], ca[1], ctx, "the event", null, "event", kc) ?? SameArgument(ra[2], ca[2], ctx, "the handler", null, null, kc);
            return w == null ? null : at + ": " + w;
        }
        static string PatchArguments(IlInstr r, IlInstr c, ClassContext ctx, Compared kc = null)
        {
            string at = "'" + r.Indexed + "' -> '" + c.Indexed + "'";
            if (MemberKey(r) != "HarmonyLib.Harmony::Patch" || Hub(ctx, c) != "install") return at + ": only Harmony.Patch -> HookHub.Patch has a positional form";
            var ra = CallArgs(ctx.RFlow, r, out int rr); var ca = CallArgs(ctx.CFlow, c, out int cr);
            if (ra == null || ca == null || rr != 1 || cr != 0) return at + ": the install arguments cannot be traced";
            // review round 5: the target may become a HookHub target designator (TargetConversion); the Harmony instance stays
            // the same expression
            var w = SameArgument(ra[0], ArgOfType(ca, 0, c, "HarmonyLib.Harmony", 0), ctx, "the Harmony instance", null, null, kc)
                 ?? SameArgument(ArgOfType(ra, 1, r, "System.Reflection.MethodBase", 0), ArgOfType(ca, 0, c, "System.Reflection.MethodBase", 0), ctx, "the target", null, "target", kc);
            if (w != null) return at + ": " + w;
            int rn = IlParse.ParamTypes(r.Operand).Count(t => t == "HarmonyLib.HarmonyMethod"), cn = IlParse.ParamTypes(c.Operand).Count(t => t == "HarmonyLib.HarmonyMethod");
            for (int k = 0; k < Math.Max(rn, cn); k++)
            {
                string slot = k < PatchSlots.Length ? PatchSlots[k] : null;
                var rs = k < rn ? ArgOfType(ra, 1, r, "HarmonyLib.HarmonyMethod", k) : null; var cs = k < cn ? ArgOfType(ca, 0, c, "HarmonyLib.HarmonyMethod", k) : null;
                string what = "the " + (slot ?? "HarmonyMethod argument " + (k + 1));
                // review round 4: a HookHub patch designator in the slot is compared field by field with the HarmonyMethod it
                // replaces (patch type, method name, priority, before, after), so a changed priority does not ride along.
                // Review round 5: also as one branch of `cond ? null : designator` against `cond ? null : new HarmonyMethod(..)`
                // (the CoopDiag helper shape; the condition is code both sides share)
                int cd = -1, cNull = -1, rh = -1, rNull = -1;
                if (cs != null && cs.All(p => p >= 0))
                    foreach (var p in cs) { var x = ctx.C.Body[p]; if (Hub(ctx, x) == "patch") cd = cd < 0 ? p : -2; else if (x.Op == "ldnull" && cs.Count == 2) cNull = p; }
                if (cd >= 0 && cs.Count == 2 && cNull < 0) cd = -2;
                if (cd >= 0 && cs.Count == 2 && rs != null && rs.Count == 2 && rs.All(p => p >= 0))
                    foreach (var p in rs) { if (ctx.R.Body[p].Op == "ldnull") rNull = p; else rh = p; }
                if (cd >= 0 && cs.Count == 2 && (rNull < 0 || rh < 0)) w = what + " is `cond ? null : designator` in C but not `cond ? null : HarmonyMethod` in R";
                else if (cd >= 0)
                {
                    var rsub = cs.Count == 2 ? new HashSet<int> { rh } : rs;
                    w = PatchSpecs(rsub, cd, ctx, what, slot, r.Index, kc);
                    if (w == null && cs.Count == 2 && kc != null) { kc.R.Add(rNull); kc.C.Add(cNull); }
                }
                else w = SameArgument(rs, cs, ctx, what, slot, null, kc);
                if (w != null) return at + ": " + w;
            }
            return null;
        }

        /// <summary>A patch-method specification: the patch type, the method name, the priority (-1 when not set) and the
        /// before/after owner lists.</summary>
        sealed class PatchSpec { public string Type, Name, Before = "", After = ""; public long Priority = -1; public override string ToString() => Type + "::" + Name + " priority=" + Priority + " before=[" + Before + "] after=[" + After + "]"; }

        /// <summary>Review round 4 (finding "G-PARITY FAILs the correct conversion of the dominant SRC install shapes", HOOK
        /// part): R's `new HarmonyMethod(typeof(T).GetMethod("M", flags)) { priority = p, before = .., after = .. }` (or
        /// `new HarmonyMethod(typeof(T), "M")`) and C's `HookHub.Prefix/Postfix/Finalizer/Transpiler(typeof(T), "M", p,
        /// before, after)` name the same patch method with the same order data, and the designator kind is the slot. Any
        /// other R form (a MethodInfo held in a local, a lookup with parameter types) is not traced: unexplained.</summary>
        static string PatchSpecs(HashSet<int> rs, int cDesignator, ClassContext ctx, string what, string slot, int rOuter, Compared k = null)
        {
            var d = ctx.C.Body[cDesignator];
            if (slot != null && !string.Equals(IlParse.MemberName(d.Operand), slot, StringComparison.OrdinalIgnoreCase)) return what + " is a HookHub." + IlParse.MemberName(d.Operand) + " designator";
            var c = CPatchSpec(d, ctx, out var cw);
            if (c == null) return what + ": " + cw;
            if (rs == null || rs.Count != 1 || rs.First() < 0) return what + " is null on the R side or cannot be traced";
            var r = RPatchSpec(rs.First(), ctx, out var rw, rOuter);
            if (r == null) return what + ": " + rw;
            if (r.ToString() != c.ToString()) return what + " names " + r + " in R and " + c + " in C";
            if (k != null)
            {
                // the compared instructions: the HarmonyMethod (its lookup, its object-initializer stores and their values) and
                // the designator with its arguments
                var rsub = ArgTreeOf(ctx.RFlow, ctx.R.Body, rs); var csub = ArgTreeOf(ctx.CFlow, ctx.C.Body, new HashSet<int> { cDesignator });
                if (rsub != null) k.R.UnionWith(rsub);
                if (csub != null) k.C.UnionWith(csub);
                foreach (var i in (rsub ?? new HashSet<int>()).Where(i => ctx.R.Body[i].Op == "dup").ToList())
                    foreach (var k2 in ctx.RFlow.Consumers[i].Where(x => x != rOuter && ctx.R.Body[x].Op == "stfld"))
                    { k.R.Add(k2); var t2 = ArgTreeOf(ctx.RFlow, ctx.R.Body, ctx.RFlow.Popped[k2].Last()); if (t2 != null) k.R.UnionWith(t2); }
                // the before/after string arrays of the designator: their element stores
                foreach (var i in (csub ?? new HashSet<int>()).Where(i => ctx.C.Body[i].Op == "dup").ToList())
                    foreach (var k2 in ctx.CFlow.Consumers[i].Where(x => x != cDesignator && ctx.C.Body[x].Op == "stelem.ref"))
                    { k.C.Add(k2); foreach (var set in ctx.CFlow.Popped[k2]) { var t2 = ArgTreeOf(ctx.CFlow, ctx.C.Body, set); if (t2 != null) k.C.UnionWith(t2); } }
                foreach (var i in (rsub ?? new HashSet<int>()).ToList().Where(i => ctx.R.Body[i].Op == "dup"))
                    foreach (var k2 in ctx.RFlow.Consumers[i].Where(x => x != rOuter && ctx.R.Body[x].Op == "stelem.ref"))
                    { k.R.Add(k2); foreach (var set in ctx.RFlow.Popped[k2]) { var t2 = ArgTreeOf(ctx.RFlow, ctx.R.Body, set); if (t2 != null) k.R.UnionWith(t2); } }
            }
            return null;
        }
        static PatchSpec CPatchSpec(IlInstr d, ClassContext ctx, out string why)
        {
            why = null;
            var ps = IlParse.ParamTypes(d.Operand);
            var a = CallArgs(ctx.CFlow, d, out int recv);
            if (a == null || recv != 0 || ps.Count != 5 || ps[0] != "System.Type" || ps[1] != "String" || ps[2] != "Int32" || ps[3] != "String[]" || ps[4] != "String[]")
            { why = "the designator " + d.Indexed + " is not (Type, String, Int32, String[], String[]) or cannot be traced"; return null; }
            var s = new PatchSpec { Type = TypeTokenOf(ctx.CFlow, ctx.C.Body, a[0]), Name = ConstString(ctx.C.Body, a[1]) };
            var p = Single(ctx.C.Body, a[2]); var pv = p == null ? null : IlParse.LdcValue(p);
            if (s.Type == null || s.Name == null || pv == null) { why = "the designator's type, name and priority must be typeof, a string and a constant"; return null; }
            s.Priority = pv.Value;
            s.Before = StringArray(ctx.CFlow, ctx.C.Body, a[3], d.Index); s.After = StringArray(ctx.CFlow, ctx.C.Body, a[4], d.Index);
            if (s.Before == null || s.After == null) { why = "the designator's before/after must be null or constant string arrays"; return null; }
            return s;
        }
        static PatchSpec RPatchSpec(int producer, ClassContext ctx, out string why, int outer)
        {
            why = null;
            var body = ctx.R.Body; var flow = ctx.RFlow;
            // through the dup chain of an object initializer to the constructor
            var dups = new List<int>(); int at = producer;
            while (at >= 0 && body[at].Op == "dup") { dups.Add(at); var pp = flow.Popped[at]; if (pp.Count != 1 || pp[0].Count != 1) { why = "the HarmonyMethod cannot be traced"; return null; } at = pp[0].First(); }
            var ctor = at >= 0 ? body[at] : null;
            if (ctor == null || ctor.Op != "newobj" || MemberKey(ctor) != "HarmonyLib.HarmonyMethod::.ctor") { why = "the R argument is not a new HarmonyMethod"; return null; }
            var cps = IlParse.ParamTypes(ctor.Operand); var ca = CallArgs(flow, ctor, out _);
            if (ca == null) { why = "the HarmonyMethod cannot be traced"; return null; }
            var s = new PatchSpec();
            if (cps.Count == 2 && cps[0] == "System.Type" && cps[1] == "String") { s.Type = TypeTokenOf(flow, body, ca[0]); s.Name = ConstString(body, ca[1]); }
            else if (cps.Count == 1 && cps[0] == "System.Reflection.MethodInfo")
            {
                var g = Single(body, ca[0]);
                if (g == null || (g.Op != "call" && g.Op != "callvirt") || MemberKey(g) != "System.Type::GetMethod") { why = "the HarmonyMethod's MethodInfo is not typeof(T).GetMethod(name[, flags])"; return null; }
                var gps = IlParse.ParamTypes(g.Operand); var ga = CallArgs(flow, g, out int grecv);
                if (ga == null || grecv != 1 || gps.Count < 1 || gps[0] != "String" || gps.Skip(1).Any(p => p != "System.Reflection.BindingFlags")) { why = "the GetMethod lookup takes other than (name[, flags])"; return null; }
                s.Type = TypeTokenOf(flow, body, ga[0]); s.Name = ConstString(body, ga[1]);
            }
            else { why = "HarmonyMethod::.ctor(" + string.Join(",", cps) + ") has no traced form"; return null; }
            if (s.Type == null || s.Name == null) { why = "the patch type or name is not typeof / a constant string"; return null; }
            // object-initializer stores on the dup chain: priority, before, after
            foreach (var dp in dups)
                foreach (var k in flow.Consumers[dp])
                {
                    if (k == outer || dups.Contains(k)) continue;
                    var st = body[k];
                    var field = st.Op == "stfld" ? MemberKey(st) : null;
                    var sa = flow.Popped[k];
                    if (field == null || sa.Count != 2 || !In(ctx, "hook-support", st)) { why = "'" + st.Indexed + "' changes the HarmonyMethod other than by its priority/before/after"; return null; }
                    if (field == "HarmonyLib.HarmonyMethod::priority") { var v = Single(body, sa[1]); var lv = v == null ? null : IlParse.LdcValue(v); if (lv == null) { why = "the priority is not a constant"; return null; } s.Priority = lv.Value; }
                    else if (field == "HarmonyLib.HarmonyMethod::before" || field == "HarmonyLib.HarmonyMethod::after")
                    {
                        var arr = StringArray(flow, body, sa[1], k); if (arr == null) { why = "before/after is not a constant string array"; return null; }
                        if (field.EndsWith("before", StringComparison.Ordinal)) s.Before = arr; else s.After = arr;
                    }
                    else { why = "'" + st.Indexed + "' is not a priority/before/after store"; return null; }
                }
            return s;
        }
        static IlInstr Single(IList<IlInstr> body, HashSet<int> set) => set != null && set.Count == 1 && set.First() >= 0 && set.First() < body.Count ? body[set.First()] : null;
        static string ConstString(IList<IlInstr> body, HashSet<int> set) { var x = Single(body, set); return x == null ? null : IlParse.LdstrValue(x); }
        /// <summary>typeof(T): `ldtoken T; call Type::GetTypeFromHandle` -> T.</summary>
        static string TypeTokenOf(StackFlow flow, IList<IlInstr> body, HashSet<int> set)
        {
            var g = Single(body, set);
            if (g == null || !IsTypeofCall(g) || flow.Popped[g.Index].Count != 1) return null;
            var t = Single(body, flow.Popped[g.Index][0]);
            return t != null && t.Op == "ldtoken" ? t.Operand : null;
        }
        /// <summary>M1 B5b (gap G-B5-1, round-8 finding R8-2: TypeArrayArg needed a typeof for every element, so the correct
        /// conversions of SRC DownedAnchorPatch.cs:86 and InventorySlotPatch.cs:73-74 were refused): a parameter type of a
        /// lookup or a designator. typeof(T) -> T; `typeof(T).MakeByRefType()` -> "T&amp;" (the by-reference type of an out/ref
        /// parameter); with <paramref name="followLocal"/>, the load of a local that is stored exactly once (and whose address
        /// is never taken) with one of those two values -> that token. Anything else -> null. Applied to both sides alike, so a
        /// moved by-reference position or a by-value type in its place gives another type list.</summary>
        /// <summary>M1 B5b: `callvirt System.Type::MakeByRefType()` (the by-reference type of an out/ref parameter).</summary>
        static bool IsMakeByRefCall(IlInstr x) =>
            (x.Op == "callvirt" || x.Op == "call") && MemberKey(x) == "System.Type::MakeByRefType" && IlParse.ParamTypes(x.Operand).Count == 0;
        static string ArgTypeToken(StackFlow flow, IList<IlInstr> body, HashSet<int> set, bool followLocal)
        {
            var tok = TypeTokenOf(flow, body, set);
            if (tok != null) return tok;
            var g = Single(body, set);
            if (g == null) return null;
            if (IsMakeByRefCall(g) && flow.Popped[g.Index].Count == 1)
            {
                var inner = TypeTokenOf(flow, body, flow.Popped[g.Index][0]);
                return inner == null ? null : inner + "&";
            }
            if (followLocal && g.Local >= 0 && g.Op.StartsWith("ldloc", StringComparison.Ordinal) && !g.Op.StartsWith("ldloca", StringComparison.Ordinal))
            {
                var writes = body.Where(y => y.Local == g.Local && (y.Op.StartsWith("stloc", StringComparison.Ordinal) || y.Op.StartsWith("ldloca", StringComparison.Ordinal))).ToList();
                if (writes.Count != 1 || !writes[0].Op.StartsWith("stloc", StringComparison.Ordinal) || writes[0].Index >= flow.Popped.Length || flow.Popped[writes[0].Index].Count != 1) return null;
                return ArgTypeToken(flow, body, flow.Popped[writes[0].Index][0], false);
            }
            return null;
        }
        /// <summary>null -> "" ; a constant string array `ldc n; newarr String; (dup; ldc i; ldstr s; stelem.ref)*` -> the
        /// strings joined by ','; anything else -> null.</summary>
        static string StringArray(StackFlow flow, IList<IlInstr> body, HashSet<int> set, int outer)
        {
            var x = Single(body, set);
            if (x == null) return null;
            if (x.Op == "ldnull") return "";
            var dups = new List<int>(); int at = x.Index;
            while (body[at].Op == "dup") { dups.Add(at); var pp = flow.Popped[at]; if (pp.Count != 1 || pp[0].Count != 1 || pp[0].First() < 0) return null; at = pp[0].First(); }
            if (body[at].Op != "newarr" || body[at].Operand != "String") return null;
            var items = new SortedDictionary<long, string>();
            foreach (var dp in dups)
                foreach (var k in flow.Consumers[dp])
                {
                    if (k == outer || dups.Contains(k) || body.Count <= k) continue;
                    if (body[k].Op != "stelem.ref" || flow.Popped[k].Count != 3) return null;
                    var i = Single(body, flow.Popped[k][1]); var v = Single(body, flow.Popped[k][2]);
                    var iv = i == null ? null : IlParse.LdcValue(i); var sv = v == null ? null : IlParse.LdstrValue(v);
                    if (iv == null || sv == null) return null;
                    items[iv.Value] = sv;
                }
            return string.Join(",", items.Values);
        }
        static string AddArguments(IlInstr r, IlInstr c, ClassContext ctx, Compared kc = null)
        {
            string at = "'" + r.Indexed + "' -> '" + c.Indexed + "'";
            if (Hub(ctx, c) != "install-native") return at + ": no positional HookHub form";
            var ra = CallArgs(ctx.RFlow, r, out int rr); var ca = CallArgs(ctx.CFlow, c, out int cr);
            if (ra == null || ca == null || cr != 0) return at + ": the install arguments cannot be traced";
            var cDel = ArgOfType(ca, 0, c, "System.Delegate", 0); var cEv = ArgOfType(ca, 0, c, "System.Reflection.EventInfo", 0);
            if (MemberKey(r) == "System.Reflection.EventInfo::AddEventHandler")
            {
                if (rr != 1 || ra.Count != 3) return at + ": the install arguments cannot be traced";
                if (cEv == null) return at + ": HookHub." + IlParse.MemberName(c.Operand) + " does not take the event";
                var w = SameArgument(ra[1], null, ctx, "the event target", null, null, kc);
                if (w != null) return at + ": " + w + " (HookHub.AddEvent installs static events)";
                // review round 5: the event may become HookHub.Event(typeof(T), name) (EventConversion); the handler stays the
                // same expression
                w = SameArgument(ra[0], cEv, ctx, "the event", null, "event", kc) ?? SameArgument(ra[2], cDel, ctx, "the handler", null, null, kc);
                // M1 B5a (part 14, the first ported native hook): HookHub.AddEvent's probe has no R counterpart; it is null or
                // the probe designator of the part's probe row (ProbeForm)
                if (w == null)
                {
                    var cProbe = ArgOfType(ca, 0, c, "System.Reflection.MethodBase", 0);
                    if (cProbe != null) w = ProbeForm(cProbe, ctx, kc, out _);
                }
                return w == null ? null : at + ": " + w;
            }
            return at + ": no positional HookHub form";
        }

        /// <summary>M1 B5a (part 14 CoopReviveFix, the first native-hook port; gap G-B5-4: no converted part had reached
        /// G-PARITY): the probe argument of HookHub.AddEvent(ModuleId, EventInfo, Delegate, MethodBase probe) is the build's
        /// counter attribution, which Alpha2's EventInfo.AddEventHandler(null, handler) does not have. It is accepted as null
        /// or as exactly `HookHub.Method(typeof(T), "Name")` (no argument types) where T::Name is a probe row of this part in
        /// build/patch-methods.tsv (kind probe: the parts pass ties it to the handler, a method the lambda calls, or a reviewed
        /// addevent-probe row of build/partspass-rules.tsv). Its instructions go to the collector; nameIndex is the C index
        /// of its name string (HOOK's LdstrSubset exempts exactly that ldstr).</summary>
        static string ProbeForm(HashSet<int> producers, ClassContext ctx, Compared kc, out int nameIndex)
        {
            nameIndex = -1;
            var tree = ArgTree(ctx.CFlow, ctx.C.Body, producers);
            if (tree == null) return "the probe cannot be traced";
            if (IsNullTree(tree)) { Note(kc, null, tree); return null; }
            var d = Single(ctx.C.Body, producers);
            if (d == null || Hub(ctx, d) != "target" || IlParse.MemberName(d.Operand) != "Method") return "the probe is not HookHub.Method(typeof(T), name)";
            var da = CallArgs(ctx.CFlow, d, out int dr); var dps = IlParse.ParamTypes(d.Operand);
            if (da == null || dr != 0 || dps.Count != 3 || dps[0] != "System.Type" || dps[1] != "String" || dps[2] != "System.Type[]") return "the probe designator cannot be traced";
            string type = TypeTokenOf(ctx.CFlow, ctx.C.Body, da[0]), name = ConstString(ctx.C.Body, da[1]);
            var types = TypeArrayArg(ctx.CFlow, ctx.C.Body, da, dr, dps, d.Index);
            if (type == null || name == null || types != "") return "the probe must be HookHub.Method(typeof(T), name) with no argument types";
            if (ctx.ProbeParts == null || !ctx.ProbeParts.TryGetValue(type + "::" + name, out int part) || part != ctx.ModuleIdValue)
                return "the probe " + type + "::" + name + " is no probe row of part " + ctx.ModuleIdValue.ToString("D2", CultureInfo.InvariantCulture) + " in build/patch-methods.tsv";
            foreach (var x in tree)
                if (!(x.Op == "ldtoken" || IsTypeofCall(x) || IsLdstr(x) || IsArrayEmptyOfType(x) || x.Index == d.Index))
                    return "the probe designator holds '" + x.Indexed + "'";
            nameIndex = tree.Where(IsLdstr).Select(x => x.Index).DefaultIfEmpty(-1).Single();
            Note(kc, null, tree);
            return null;
        }

        /// <summary>M1 B5a: the C indices of the probe designator calls (HookHub.Method) of the HookHub.AddEvent calls a hunk
        /// adds whose probe has the accepted form (ProbeForm); LookupBalance does not pair them with a lookup.</summary>
        static HashSet<int> ProbeDesignators(Hunk h, ClassContext ctx)
        {
            var set = new HashSet<int>();
            if (ctx?.CFlow == null || !ctx.CFlow.Ok || ctx.C == null) return set;
            foreach (var x in h.Added)
            {
                if (Hub(ctx, x) != "install-native") continue;
                var ca = CallArgs(ctx.CFlow, x, out int cr);
                if (ca == null || cr != 0) continue;
                var p = ArgOfType(ca, 0, x, "System.Reflection.MethodBase", 0);
                var d = p == null ? null : Single(ctx.C.Body, p);
                if (d != null && ProbeForm(p, ctx, null, out _) == null) set.Add(d.Index);
            }
            return set;
        }

        /// <summary>M1 B5a: the C indices of the probe names of the HookHub.AddEvent calls a hunk adds whose probe has the
        /// accepted form (ProbeForm); HOOK's LdstrSubset does not ask the hunk to remove those strings.</summary>
        static HashSet<int> ProbeNames(Hunk h, ClassContext ctx)
        {
            var set = new HashSet<int>();
            if (ctx?.CFlow == null || !ctx.CFlow.Ok || ctx.C == null) return set;
            foreach (var x in h.Added)
            {
                if (Hub(ctx, x) != "install-native") continue;
                var ca = CallArgs(ctx.CFlow, x, out int cr);
                if (ca == null || cr != 0) continue;
                var p = ArgOfType(ca, 0, x, "System.Reflection.MethodBase", 0);
                if (p != null && ProbeForm(p, ctx, null, out int ni) == null && ni >= 0) set.Add(ni);
            }
            return set;
        }

        /// <summary>TARGET is a one-to-one conversion that keeps the member (review round 2): the removed target lookups (the
        /// target-lookup rows, with their kind) and the added HookHub target designators pair in order, with a compatible
        /// kind (method -> Method, Explicit, Dccm or Nested; ctor -> Ctor; a property read through a getter/setter
        /// target-support row -> Getter/Setter; a bare property lookup -> Getter or Setter), the same member name and, when
        /// the lookup names its type by typeof, the same type.</summary>
        static string LookupBalance(Hunk h, ClassContext ctx)
        {
            var lookups = h.Removed.Where(x => In(ctx, "target-lookup", x)).ToList();
            // M1 B5a: an AddEvent probe designator (ProbeForm) converts no lookup; it is HOOK's own argument
            var probes = ProbeDesignators(h, ctx);
            var targets = h.Added.Where(x => IsDesignator(ctx, x) && !probes.Contains(x.Index)).ToList();
            if (lookups.Count != targets.Count) return "removes " + lookups.Count + " target lookup(s) and adds " + targets.Count + " HookHub target/event designator(s); TARGET converts each lookup one to one";
            for (int i = 0; i < lookups.Count; i++)
            {
                var w = PairConversion(lookups[i], targets[i], ctx);
                if (w != null) return w;
            }
            return null;
        }
        /// <summary>Review round 7: the designators a lookup pairs with: the target designators and HookHub.Event.</summary>
        static bool IsDesignator(ClassContext ctx, IlInstr x) { var r = Hub(ctx, x); return r == "target" || r == "event"; }
        /// <summary>One lookup/designator pair of LookupBalance and TargetCompared (null = the same member).</summary>
        static string PairConversion(IlInstr l, IlInstr d, ClassContext ctx)
        {
            string lk = LookupKind(l, ctx), dk = DesignatorKind(d);
            if (!(lk == dk || (lk == "property" && (dk == "getter" || dk == "setter"))))
                return "the " + lk + " lookup '" + l.Indexed + "' becomes HookHub." + IlParse.MemberName(d.Operand) + "; TARGET keeps the member kind";
            // review round 7 (finding "G-PARITY cannot explain the native-event conversion of any SRC site"): a standalone
            // Type.GetEvent(name[, flags]) -> HookHub.Event(Type, name) converts as the AddEvent argument does (EventConversion:
            // the same declaring type, typeof or a name-string row, and the same name)
            if (lk == "event") return ctx?.RFlow != null && ctx.CFlow != null ? EventConversion(l, d, ctx) : "the event lookup '" + l.Indexed + "' cannot be traced";
            // review round 6 (finding "TARGET accepts the same conversion with the parameter types dropped"): a standalone
            // lookup converts as an install argument does (TargetConversion: kind, name, declaring type and the
            // parameter types in order); a run-time declaring type keeps its expression
            return SameLookupName(l, d, ctx) ?? (ctx?.RFlow != null && ctx.CFlow != null ? TargetConversion(l, d, ctx) : SameLookupType(l, d, ctx));
        }
        /// <summary>Review round 7 (finding "TARGET rejects the minimal correct conversion of a target held in a MethodInfo
        /// variable", t6c/t7c): `(MethodInfo)HookHub.Method(..)` (castclass or isinst) restores the lookup's static type. The
        /// cast is TARGET support only when its single producer is a target designator and its type is the designator's
        /// member kind (ConstructorInfo for Ctor, MethodInfo for the others); TieCheck ties it to the designator.</summary>
        static bool DesignatorCast(ClassContext c, IlInstr x)
        {
            if ((x.Op != "castclass" && x.Op != "isinst") || c?.C == null || c.CFlow == null || !c.CFlow.Ok) return false;
            if (x.Index < 0 || x.Index >= c.CFlow.Popped.Length || c.CFlow.Popped[x.Index].Count != 1) return false;
            var d = Single(c.C.Body, c.CFlow.Popped[x.Index][0]);
            if (d == null || Hub(c, d) != "target") return false;
            return x.Operand == (DesignatorKind(d) == "ctor" ? "System.Reflection.ConstructorInfo" : "System.Reflection.MethodInfo");
        }
        /// <summary>Review round 6 (finding "TARGET FAILs the correct conversion of every standalone typed lookup"): the
        /// instructions each lookup/designator pair of a TARGET hunk compared (TargetConversion): the lookup, its getter/setter
        /// support call and the producers of its arguments; the designator and the producers of its arguments. ArgumentHunks
        /// attaches a split-off hunk (the BindingFlags and binder of `GetMethod(name, flags, null, types, null)`) only inside
        /// them, after NeutralRule and BranchTargets.</summary>
        public static IEnumerable<Compared> TargetCompared(Hunk h, ClassContext c)
        {
            if (c?.Rules == null || c.R == null || c.C == null || c.RFlow == null || c.CFlow == null || !c.RFlow.Ok || !c.CFlow.Ok) yield break;
            var lookups = h.Removed.Where(x => In(c, "target-lookup", x)).ToList();
            var targets = h.Added.Where(x => IsDesignator(c, x)).ToList();
            if (lookups.Count != targets.Count) yield break;
            for (int i = 0; i < lookups.Count; i++)
            {
                // review round 7: the event pairs and the designator casts too
                if (PairConversion(lookups[i], targets[i], c) != null) continue;
                var k = new Compared();
                k.R.Add(lookups[i].Index);
                var ra = CallArgs(c.RFlow, lookups[i], out _);
                if (ra != null) foreach (var set in ra) { var t = ArgTreeOf(c.RFlow, c.R.Body, set); if (t != null) k.R.UnionWith(t); }
                foreach (var con in FlowConsumers(c.RFlow, c.R.Body, lookups[i].Index))
                    if (In(c, "target-support", c.R.Body[con])) k.R.Add(con);
                k.C.Add(targets[i].Index);
                var ca = CallArgs(c.CFlow, targets[i], out _);
                if (ca != null) foreach (var set in ca) { var t = ArgTreeOf(c.CFlow, c.C.Body, set); if (t != null) k.C.UnionWith(t); }
                foreach (var con in c.CFlow.Consumers[targets[i].Index])
                    if (con >= 0 && con < c.C.Body.Count && DesignatorCast(c, c.C.Body[con])) k.C.Add(con);
                yield return k;
            }
        }
        static string LookupKind(IlInstr x, ClassContext ctx)
        {
            var kind = ctx.Rules.Extra("target-lookup", MemberKey(x)) ?? "method";
            if (kind != "property") return kind;
            foreach (var c in FlowConsumers(ctx?.RFlow, ctx?.R?.Body, x.Index))
            {
                var k = ctx.Rules.Extra("target-support", MemberKey(ctx.R.Body[c]));
                if (k == "getter" || k == "setter") return k;
            }
            return kind;
        }
        /// <summary>The instructions that consume the value instruction i pushes, through dup, castclass and isinst.</summary>
        static List<int> FlowConsumers(StackFlow flow, IList<IlInstr> body, int i)
        {
            var list = new List<int>();
            if (flow == null || !flow.Ok || body == null || i < 0 || i >= body.Count) return list;
            var seen = new HashSet<int>(); var todo = new Stack<int>(); todo.Push(i);
            while (todo.Count > 0)
                foreach (var c in flow.Consumers[todo.Pop()])
                {
                    if (!seen.Add(c)) continue;
                    var op = body[c].Op;
                    if (op == "dup" || op == "castclass" || op == "isinst") todo.Push(c); else list.Add(c);
                }
            return list;
        }
        static string DesignatorKind(IlInstr d)
        {
            switch (IlParse.MemberName(d.Operand)) { case "Ctor": return "ctor"; case "Getter": return "getter"; case "Setter": return "setter"; case "Event": return "event"; default: return "method"; }
        }
        /// <summary>The member name a lookup and a designator take (their first String argument): equal constants, or the same
        /// expression (locals through the mapping). Ctor, Dccm and Nested designators carry no comparable member name
        /// (LdstrSubset still holds their strings).</summary>
        static string SameLookupName(IlInstr l, IlInstr d, ClassContext ctx)
        {
            var dm = IlParse.MemberName(d.Operand);
            if (dm == "Ctor") return null;
            // review round 4 (finding "arguments of converted calls ride along", TARGET part): a Nested designator's prefix and
            // a Dccm designator's member name (its second string) are compared with the lookup's name too
            var rn = NameArg(ctx?.RFlow, ctx?.R?.Body, l, ctx, true); var cn = NameArg(ctx?.CFlow, ctx?.C?.Body, d, ctx, false, dm == "Dccm" ? 1 : 0);
            if (rn == null || cn == null) return "the member name of '" + l.Indexed + "' or '" + d.Indexed + "' cannot be traced";
            return rn == cn ? null : "the lookup '" + l.Indexed + "' names " + rn.Substring(2).Trim() + ", the designator '" + d.Indexed + "' names " + cn.Substring(2).Trim();
        }
        static string NameArg(StackFlow flow, IList<IlInstr> body, IlInstr call, ClassContext ctx, bool r, int nth = 0)
        {
            var pts = IlParse.ParamTypes(call.Operand);
            int at = -1;
            for (int i = 0, seen = 0; i < pts.Count; i++) if (pts[i] == "String" && seen++ == nth) { at = i; break; }
            var a = CallArgs(flow, call, out int recv);
            if (at < 0 || a == null) return null;
            var set = a[recv + at];
            if (set.Count == 1 && set.First() >= 0 && body[set.First()].Op == "ldstr") return "s:" + IlParse.LdstrValue(body[set.First()]);
            var t = ArgTree(flow, body, set);
            return t == null ? null : "e:" + Canon(t, ctx, r);
        }
        /// <summary>When the lookup names its type by typeof (the receiver of a System.Type lookup), the designator's Type
        /// arguments name it too. A run-time Type is FIND's, TRANSITIONAL's or HELPER's business.</summary>
        static string SameLookupType(IlInstr l, IlInstr d, ClassContext ctx)
        {
            var ra = CallArgs(ctx?.RFlow, l, out int rr);
            if (ra == null) return "the type of '" + l.Indexed + "' cannot be traced";
            HashSet<int> rs;
            if (IlParse.Owner(l.Operand) == "System.Type") { if (rr != 1) return "the type of '" + l.Indexed + "' cannot be traced"; rs = ra[0]; }
            else { rs = ArgOfType(ra, rr, l, "System.Type", 0); if (rs == null) return null; }
            var rt = ArgTree(ctx.RFlow, ctx.R.Body, rs);
            if (rt == null) return "the type of '" + l.Indexed + "' cannot be traced";
            var rTok = rt.Where(x => x.Op == "ldtoken").Select(x => x.Operand).ToList();
            if (rTok.Count == 0) return null;
            var ca = CallArgs(ctx.CFlow, d, out int cr);
            if (ca == null) return "the type of '" + d.Indexed + "' cannot be traced";
            var cTok = new HashSet<string>(StringComparer.Ordinal);
            var ps = IlParse.ParamTypes(d.Operand);
            for (int i = 0; i < ps.Count; i++)
                if (ps[i] == "System.Type")
                {
                    var t = ArgTree(ctx.CFlow, ctx.C.Body, ca[cr + i]);
                    if (t == null) return "the type of '" + d.Indexed + "' cannot be traced";
                    foreach (var x in t.Where(x => x.Op == "ldtoken")) cTok.Add(x.Operand);
                }
            var missing = rTok.Where(t => !cTok.Contains(t)).ToList();
            return missing.Count == 0 ? null : "the lookup '" + l.Indexed + "' looked in " + string.Join(",", missing) + ", which the designator '" + d.Indexed + "' does not name";
        }

        /// <summary>Review finding "neutral instructions ride along": a neutral instruction (constant, local or argument
        /// load or store, dup, pop, branch, arithmetic) of an explained hunk must be (a) part of the argument expression of
        /// an instruction the class owns on the same side of the hunk (directly or through other such neutral
        /// instructions; StackFlow), or (b) present unchanged on the other side of the hunk (paired in order; locals through
        /// the R->C local mapping), or (c) a pop or store of a value that an owned instruction of the same side produced,
        /// and (review round 3) for a store to a local or argument only when no instruction of that side outside the
        /// removed/added code reads it (a removed `stloc` whose local matched code still reads changes that code). HELPER
        /// may also feed the helper call of its site, which both sides share. A removal class (PIN, PROXYV) may remove (or
        /// add) a condition on an owned value, the jumps of the code it removes and the exception pop of a removed handler;
        /// any other class keeps each branch on both sides. REPORT and ENTRY add no store, pop or branch. Branch targets
        /// are BranchTargets' business.</summary>
        public static string NeutralRule(Hunk h, ClassContext ctx, ClassRule[] rules, HashSet<int> ownR = null, HashSet<int> ownC = null)
        {
            bool removal = rules.Any(r => r.RemovalSinks), noAddedSinks = rules.Any(r => r.NoAddedSinks), helper = rules.Any(r => r.Name == "HELPER");
            // review round 5: the guarded typeof of FIND's "typed + Present" form brings its own branches and ldnull, checked
            // instruction by instruction by GuardedTypeofs and paired by Pairs
            var guardedAdded = rules.Any(r => r.Name == "FIND") ? new HashSet<int>(GuardedTypeofs(h, ctx).SelectMany(g => g.Pattern)) : new HashSet<int>();
            var pairedR = new HashSet<IlInstr>(); var pairedC = new HashSet<IlInstr>();
            foreach (var (pr, pc) in NeutralPairs(h, ctx)) { pairedR.Add(pr); pairedC.Add(pc); }
            foreach (var removed in new[] { true, false })
            {
                var side = removed ? h.Removed : h.Added;
                var flow = removed ? ctx?.RFlow : ctx?.CFlow;
                var body = removed ? ctx?.R?.Body : ctx?.C?.Body;
                var map = removed ? ctx?.Diff?.MapR : ctx?.Diff?.MapC;
                var idx = new HashSet<int>(side.Select(x => x.Index));
                // review round 5: an argument hunk (ArgumentHunks) may feed the instructions its pair's check compared
                var own = removed ? ownR : ownC;
                bool Owned(IlInstr x) => !IsNeutral(x) && rules.Any(r => removed ? r.OwnsRemoved(x, ctx) : r.OwnsAdded(x, ctx));
                bool OwnedAt(int i) => body != null && i >= 0 && i < body.Count && ((idx.Contains(i) && Owned(body[i])) || (own != null && own.Contains(i) && (!idx.Contains(i) || !IsNeutral(body[i]))));
                // M1 B5b (gap G-B5-2): in the pin-table form the typed target's designator (PinTargetArgument checks it) is the
                // other instruction a HELPER hunk's values may feed (SplitTrailingArgs puts it into a hunk of its own)
                bool HelperCallAt(int i) => helper && body != null && i >= 0 && i < body.Count && IsCall(body[i]) &&
                                            (ctx.HelperKeys.Contains(body[i].Operand) || (!removed && ctx.HelperPairs.Count > 0 && Hub(ctx, body[i]) == "target"));
                var memo = new Dictionary<int, bool>();
                bool Consumed(int i, int depth)
                {
                    if (flow == null || !flow.Ok || body == null || depth > 64) return false;
                    if (memo.TryGetValue(i, out var v)) return v;
                    memo[i] = false;
                    var cs = flow.Consumers[i];
                    bool ok = flow.Pushes[i] > 0 && cs.Count > 0 &&
                              cs.All(c => OwnedAt(c) || HelperCallAt(c) || (idx.Contains(c) && IsNeutral(body[c]) && Consumed(c, depth + 1)));
                    memo[i] = ok;
                    return ok;
                }
                bool PopsOwned(int i, bool exceptionOk) => flow != null && flow.Ok && body != null && flow.Popped[i].Count > 0 &&
                    flow.Popped[i].All(set => set.Count > 0 && set.All(p => (p >= 0 && OwnedAt(p)) || (p == -2 && exceptionOk)));
                // review round 3: a store whose variable code outside the hunks reads changes that code
                bool ReadOutside(IlInstr store)
                {
                    if (body == null || map == null) return true;
                    for (int j = 0; j < body.Count; j++)
                    {
                        if (j < map.Length && map[j] < 0) continue;
                        var y = body[j];
                        if (store.Local >= 0 ? (y.Local == store.Local && !y.Op.StartsWith("stloc", StringComparison.Ordinal)) : (ArgIndex(y) == ArgIndex(store) && !y.Op.StartsWith("starg", StringComparison.Ordinal))) return true;
                    }
                    return false;
                }
                // review round 7 (finding "PIN rejects the correct removal of the hlboot pin written with
                // GetDirectoryName(...)??\"\""): a removal class removes the null-coalescing idiom of a value it owns,
                // `dup; brtrue L; pop; <constant>; L:`, when the dup's input is owned and the joined value (the dup's or the
                // constant) goes only to owned instructions; the dup, the branch, the pop and the constant go with it
                var coalesced = new HashSet<int>();
                if (removal && removed && flow != null && flow.Ok && body != null)
                    foreach (var x in side)
                    {
                        int i = x.Index;
                        if (x.Op != "dup" || i + 4 >= body.Count || !idx.Contains(i + 1) || !idx.Contains(i + 2) || !idx.Contains(i + 3)) continue;
                        IlInstr b = body[i + 1], p = body[i + 2], k = body[i + 3];
                        if (!(b.Op == "brtrue" || b.Op == "brtrue.s") || b.Targets == null || b.Targets.Length != 1 || b.Targets[0] != i + 4) continue;
                        if (p.Op != "pop" || !(k.Op == "ldstr" || k.Op == "ldnull" || IlParse.LdcValue(k).HasValue)) continue;
                        bool TakesDup(int j) => flow.Popped[j].Count == 1 && flow.Popped[j][0].Count == 1 && flow.Popped[j][0].Contains(i);
                        if (flow.Popped[i].Count != 1 || !flow.Popped[i][0].All(q => q >= 0 && OwnedAt(q)) || !TakesDup(i + 1) || !TakesDup(i + 2)) continue;
                        var join = new HashSet<int>(flow.Consumers[i].Where(q => q != i + 1 && q != i + 2));
                        if (join.Count == 0 || !join.SetEquals(flow.Consumers[i + 3]) || !join.All(OwnedAt)) continue;
                        coalesced.UnionWith(new[] { i, i + 1, i + 2, i + 3 });
                    }
                foreach (var x in side)
                {
                    if (!IsNeutral(x) || x.Op == "nop" || (removed ? pairedR : pairedC).Contains(x)) continue;
                    if (!removed && guardedAdded.Contains(x.Index)) continue;
                    if (coalesced.Contains(x.Index)) continue;
                    // M1 B5b (D-M1-12): a removed load of a verifier's out local is PROXYV's anchor (CheckProxyCore pairs it
                    // with the proxyv-core constant that takes its place)
                    if (removed && rules.Any(r => r.Name == "PROXYV") && ProxyOutLoad(x, ctx)) continue;
                    string where = (removed ? "removed" : "added") + " '" + x.Indexed + "'";
                    if (!removed && noAddedSinks && (SinkOp.IsMatch(x.Op) || x.Targets != null)) return where + ": this class adds no store, pop or branch";
                    if (x.Targets != null)
                    {
                        if (!removal) return where + ": a branch the other side of the hunk does not have";
                        if (IsCondBranch(x) && !PopsOwned(x.Index, false)) return where + ": a condition that does not test a value the class owns";
                        continue;
                    }
                    if (Consumed(x.Index, 0)) continue;
                    if (SinkOp.IsMatch(x.Op) && PopsOwned(x.Index, removal && removed && x.Op == "pop"))
                    {
                        if (x.Op != "pop" && ReadOutside(x)) return where + ": stores into a variable that code outside the hunk reads";
                        continue;
                    }
                    // M1 B2c: a conversion that a gate-member row names for the FaultGate member it converts (CheckGateMap
                    // pairs it with its row)
                    if (!removed && rules.Any(r => r.Name == "GATE") && IsGateConversion(x, ctx, h.Added)) continue;
                    return where + ": not an argument of an instruction the class owns, not on the other side of the hunk, not a store of an owned value" +
                        (flow == null || !flow.Ok ? " (stack flow not followed)" : "");
                }
            }
            return null;
        }
        internal static int ArgIndex(IlInstr x)
        {
            var m = Regex.Match(x.Op, @"^(ldarg|ldarga|starg)(\.([0-3]))?(\.s)?$");
            if (!m.Success) return -1;
            if (m.Groups[3].Success) return int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            return int.TryParse(x.Operand, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1;
        }

        /// <summary>NeutralRule's pairing of the hunk's neutral instructions (M1 B9 fixes round 1: shared with KeptBranchPairs):
        /// the longest common subsequence of the removed and the added neutral instructions under SameNeutral, earliest match
        /// first, in order.</summary>
        static List<(IlInstr R, IlInstr C)> NeutralPairs(Hunk h, ClassContext ctx)
        {
            var pairs = new List<(IlInstr R, IlInstr C)>();
            var rn = h.Removed.Where(IsNeutral).ToList(); var cn = h.Added.Where(IsNeutral).ToList();
            var L = new int[rn.Count + 1, cn.Count + 1];
            for (int i = rn.Count - 1; i >= 0; i--)
                for (int j = cn.Count - 1; j >= 0; j--)
                    L[i, j] = SameNeutral(rn[i], cn[j], ctx) ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
            for (int i = 0, j = 0; i < rn.Count && j < cn.Count;)
            {
                if (SameNeutral(rn[i], cn[j], ctx) && L[i, j] == L[i + 1, j + 1] + 1) { pairs.Add((rn[i], cn[j])); i++; j++; }
                else if (L[i + 1, j] >= L[i, j + 1]) i++;
                else j++;
            }
            return pairs;
        }

        /// <summary>M1 B9 fixes round 1 (verifier finding "B9b's conditional-branch unpairing lets a class hunk explain two kept
        /// branches whose targets are swapped", a regression from the m1/b08 engine): since B9b IlDiff leaves a matched pair of
        /// conditional branches whose targets anchor apart unmatched, so a kept branch whose target moved joins the class hunk
        /// around it. BranchTargets compares the SETS of places the removed and the added branches go to, which a swap of two
        /// targets passes. A class that keeps each branch on both sides (no removal class: NeutralRule pairs every removed
        /// branch with an added one of the same text, in order) keeps each pair's target too: each pair of conditional
        /// branches, as NeutralRule pairs them, jumps to the same place through the alignment (what IlDiff required of a
        /// matched pair before B9b). The branches of FIND's guarded typeof are GuardedTypeofs' (checked there).</summary>
        public static string KeptBranchPairs(Hunk h, ClassContext ctx)
        {
            if (ctx?.Diff == null || ctx.R == null || ctx.C == null) return null;
            int n = ctx.R.Body.Count, m = ctx.C.Body.Count;
            var guarded = new HashSet<int>(GuardedTypeofs(h, ctx).SelectMany(g => g.Pattern));
            foreach (var (x, y) in NeutralPairs(h, ctx))
            {
                if (!IsCondBranch(x) || !IsCondBranch(y) || guarded.Contains(y.Index)) continue;
                bool same = x.Targets.Length == y.Targets.Length;
                for (int k = 0; same && k < x.Targets.Length; k++) same = IlDiff.AnchorR(ctx.Diff, x.Targets[k], n, m) == IlDiff.AnchorC(ctx.Diff, y.Targets[k], m);
                if (!same) return "the kept branch '" + x.Indexed + "' and its pair '" + y.Indexed + "' (in order) jump to different places";
            }
            return null;
        }

        static bool SameNeutral(IlInstr x, IlInstr y, ClassContext ctx)
        {
            if (x.Text != y.Text) return false;
            if (x.Local < 0 || y.Local < 0 || ctx?.Diff == null) return true;
            if (ctx.Diff.LocalR2C.TryGetValue(x.Local, out var c)) return c == y.Local;
            if (ctx.Diff.LocalC2R.TryGetValue(y.Local, out var r)) return r == x.Local;
            return true;
        }

        /// <summary>Review finding "added branch targets are never validated": a branch the hunk adds must jump inside the
        /// hunk, to the first instruction after it (skip the removed check), or to the place a branch the hunk removes went
        /// to (through the alignment); the same holds the other way round for a removed branch, so removing a jump over
        /// kept code is no plumbing either.</summary>
        public static string BranchTargets(Hunk h, ClassContext ctx, bool exitLeaves = false, bool removal = false)
        {
            if (ctx?.Diff == null || ctx.R == null || ctx.C == null) return null;
            int n = ctx.R.Body.Count, m = ctx.C.Body.Count;
            // review round 4 (finding "PIN/PROXYV still let a removal add a jump over kept code"): a removal class adds a
            // jump only inside the hunk or to the first instruction after it (skip the removed check), never to a place a
            // removed condition went (that would skip kept code the removed check guarded)
            if (removal)
                foreach (var x in h.Added.Where(x => x.Targets != null))
                    foreach (var t in x.Targets)
                        if (t < h.CStart || t > h.CEnd) return "added '" + x.Indexed + "' jumps outside the hunk (a removal class may only jump to the first instruction after it)";
            var rAnchors = new HashSet<int>(h.Removed.Where(x => x.Targets != null).SelectMany(x => x.Targets).Select(t => IlDiff.AnchorR(ctx.Diff, t, n, m)));
            var cAnchors = new HashSet<int>(h.Added.Where(x => x.Targets != null).SelectMany(x => x.Targets).Select(t => IlDiff.AnchorC(ctx.Diff, t, m)));
            // BREADCRUMB (review round 2): a removed `ret` goes to the method exit, so the `leave` that replaces it inside the
            // breadcrumb try/finally may jump to the exit (one leave per removed ret; CheckBreadcrumb checks the structure)
            int exitCredit = exitLeaves ? h.Removed.Count(x => x.Op == "ret") : 0;
            foreach (var x in h.Added.Where(x => x.Targets != null))
            {
                bool credited = false;
                foreach (var t in x.Targets)
                    if ((t < h.CStart || t > h.CEnd) && !rAnchors.Contains(IlDiff.AnchorC(ctx.Diff, t, m)))
                    {
                        if (x.Op.StartsWith("leave", StringComparison.Ordinal) && IsExit(ctx.C, t) && (credited || exitCredit > 0)) { if (!credited) { exitCredit--; credited = true; } continue; }
                        return "added '" + x.Indexed + "' jumps outside the hunk, to no place a removed branch went to";
                    }
            }
            foreach (var x in h.Removed.Where(x => x.Targets != null))
                foreach (var t in x.Targets)
                    if ((t < h.RStart || t > h.REnd) && !cAnchors.Contains(IlDiff.AnchorR(ctx.Diff, t, n, m)))
                        return "removed '" + x.Indexed + "' jumped outside the hunk, to no place an added branch goes to";
            return null;
        }

        /// <summary>HookHub installs (the install members of hookhub-api.tsv) and HELPER calls take the part's own ModuleId;
        /// the modulehost-other members (ModuleHost.Present/TypeIfPresent/TypeAnyState) take the ModuleId of the module
        /// they ask about (D-M1-17; review round 2).</summary>
        public static bool IsOtherModuleCall(IlInstr x, ClassContext ctx) => x.Op == "call" && In(ctx, "modulehost-other", x);

        /// <summary>The ModuleId argument of a TwinCells.Platform or HELPER call whose first parameter is a ModuleId, when
        /// the call or that argument is in the hunk, is a constant. Its value: a HookHub install or a HELPER call takes the
        /// part's ModuleId; a modulehost-other call takes the module that a name the hunk replaces names: an Alpha2 part
        /// name (R-opt parts.tsv: PackParts.Present("CoopFrameFix") -> Present(07)) or a type of that part (R-opt
        /// type-origin.tsv: FindType("CoopSyncFixes") -> TypeIfPresent(19, ..)). Review round 3: any other platform call
        /// with a ModuleId is unexplained (no row says what its ModuleId must be).</summary>
        public static string ModuleIdArguments(Hunk h, ClassContext ctx)
        {
            if (ctx?.C == null || h.Added.Count == 0) return null;
            var body = ctx.C.Body; var flow = ctx.CFlow;
            var inHunk = new HashSet<int>(h.Added.Select(x => x.Index));
            for (int i = 0; i < body.Count; i++)
            {
                var x = body[i];
                if (!IsCall(x) || !(x.Operand.StartsWith("TwinCells.Platform.", StringComparison.Ordinal) || ctx.HelperKeys.Contains(x.Operand))) continue;
                var ps = IlParse.ParamTypes(x.Operand);
                bool callIn = inHunk.Contains(i);
                // M1 B2c (gap G-B2-2): a ModuleId anywhere else (a later parameter, a second one, an instance member or a
                // constructor) has no row that says which module it must be; until B3 lists such members it is unexplained
                // whenever the call or one of its ModuleId arguments is in the hunk (before B2c only a first-parameter
                // ModuleId of a static `call` was looked at)
                int mi = ps.IndexOf("TwinCells.Platform.ModuleId");
                if (mi < 0) continue;
                if (x.Op != "call" || mi != 0 || ps.LastIndexOf("TwinCells.Platform.ModuleId") != 0)
                {
                    bool argIn = false;
                    if (flow != null && flow.Ok && i < flow.Popped.Length)
                    {
                        int recv = flow.Popped[i].Count - ps.Count;
                        for (int k = 0; k < ps.Count; k++)
                            if (ps[k] == "TwinCells.Platform.ModuleId" && recv + k >= 0 && recv + k < flow.Popped[i].Count && flow.Popped[i][recv + k].Any(inHunk.Contains)) argIn = true;
                    }
                    if (callIn || argIn) return "'" + x.Indexed + "' takes a ModuleId (parameter " + (mi + 1) + (x.Op != "call" ? ", " + x.Op : "") + ") that no row of hookhub-api.tsv or parity-rules.tsv gives a meaning (B3 lists its platform members)";
                    continue;
                }
                if (flow == null || !flow.Ok || flow.Popped[i].Count != ps.Count)
                {
                    if (callIn) return "the ModuleId argument of '" + x.Indexed + "' cannot be traced";
                    continue;
                }
                var prod = flow.Popped[i][0];
                if (!callIn && !prod.Any(inHunk.Contains)) continue;
                long? v = prod.Count == 1 && prod.First() >= 0 ? IlParse.LdcValue(body[prod.First()]) : null;
                if (v == null) return "the ModuleId argument of '" + x.Indexed + "' is not a constant";
                if (HubInstall(ctx, x) || ctx.HelperKeys.Contains(x.Operand))
                {
                    if (ctx.ModuleIdValue > 0 && v != ctx.ModuleIdValue) return "ModuleId " + v + " passed to '" + x.Indexed + "' in part " + ctx.ModuleIdValue;
                }
                else if (IsOtherModuleCall(x, ctx))
                {
                    if (ctx.ModuleIdValue <= 0) continue;
                    var named = NamedModules(h, ctx, x);
                    if (!named.Contains((int)v.Value))
                        return "ModuleId " + v + " passed to '" + x.Indexed + "', but the names it replaces name " + (named.Count == 0 ? "no module (R-opt parts.tsv / type-origin.tsv)" : "module " + string.Join(",", named.OrderBy(k => k)));
                }
                else return "'" + x.Indexed + "' takes a ModuleId, but neither hookhub-api.tsv nor parity-rules.tsv (modulehost-other) says which";
            }
            return null;
        }

        /// <summary>The modules (NN) that the names around a ModuleHost call name: the strings the hunk removes, the String
        /// arguments of that call, and the String arguments of the find-lookup calls the hunk removes, each as an Alpha2
        /// part name (parts.tsv) or a type of a part (R-opt type-origin.tsv).</summary>
        static HashSet<int> NamedModules(Hunk h, ClassContext ctx, IlInstr call)
        {
            var names = new List<string>(h.Removed.Select(IlParse.LdstrValue).Where(s => s != null));
            void FromArgs(StackFlow flow, IList<IlInstr> body, IlInstr c)
            {
                var a = CallArgs(flow, c, out int recv); if (a == null) return;
                var ps = IlParse.ParamTypes(c.Operand);
                for (int k = 0; k < ps.Count; k++)
                    if (ps[k] == "String") foreach (var p in a[recv + k]) if (p >= 0 && body[p].Op == "ldstr") names.Add(IlParse.LdstrValue(body[p]));
            }
            FromArgs(ctx.CFlow, ctx.C.Body, call);
            if (ctx.R != null) foreach (var r in h.Removed.Where(r => IsCall(r) && In(ctx, "find-lookup", r))) FromArgs(ctx.RFlow, ctx.R.Body, r);
            var set = new HashSet<int>();
            foreach (var s in names)
            {
                if (ctx.PartNumbers != null && ctx.PartNumbers.TryGetValue(s, out var nn)) set.Add(nn);
                var top = TypeNameOfString(s).Split('/')[0];
                if (ctx.RTypeOrigins != null && ctx.RTypeOrigins.TryGetValue(top, out var o) && o.StartsWith("parts/", StringComparison.Ordinal) &&
                    int.TryParse(o.Substring(6, Math.Min(2, o.Length - 6)), NumberStyles.None, CultureInfo.InvariantCulture, out var tn)) set.Add(tn);
            }
            return set;
        }

        static string Prop(string member) => member.StartsWith("get_", StringComparison.Ordinal) || member.StartsWith("set_", StringComparison.Ordinal) ? member.Substring(4) : member;

        /// <summary>Every ldstr the hunk adds must also be removed by it (names compile to the same ldstr).</summary>
        static string LdstrSubset(Hunk h) => LdstrSubset(h, null);

        /// <summary>As LdstrSubset, without the added ldstr instructions whose C index is in exempt (M1 B5a: AddEvent probe
        /// names, ProbeNames).</summary>
        static string LdstrSubset(Hunk h, HashSet<int> exempt)
        {
            var removed = h.Removed.Select(IlParse.LdstrValue).Where(v => v != null).GroupBy(v => v, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var v in h.Added.Where(x => exempt == null || !exempt.Contains(x.Index)).Select(IlParse.LdstrValue).Where(v => v != null))
            {
                if (!removed.TryGetValue(v, out var n) || n == 0) return "adds the string \"" + v + "\", which the hunk does not remove";
                removed[v] = n - 1;
            }
            return null;
        }
        static string CheckRefl(Hunk h, ClassContext c)
        {
            var names = new HashSet<string>(h.Removed.Select(IlParse.LdstrValue).Where(v => v != null), StringComparer.Ordinal);
            // review round 4: a cached reflection field (ShrineLateDeathPatch.NativeFault) names its member through its REFL
            // binding row of parity-sigmap.tsv
            var bound = new HashSet<string>(h.Removed.Where(x => IsLoad(x) && c != null && c.ReflBindings.ContainsKey(x.Operand)).Select(x => c.ReflBindings[x.Operand]), StringComparer.Ordinal);
            foreach (var x in h.Added)
            {
                if (IsNeutral(x) || Regex.IsMatch(x.Text, @"^(castclass|isinst|unbox\.any|box) ")) continue;
                var name = Prop(IlParse.MemberName(x.Operand));
                if (!names.Contains(name) && !bound.Contains(OwnerType(x) + "::" + IlParse.MemberName(x.Operand)) && !bound.Contains(OwnerType(x) + "::" + name))
                    return "typed access to " + name + ", which no removed name string and no REFL binding (parity-sigmap.tsv) names";
            }
            return ReflDirection(h, c);
        }

        /// <summary>Review round 4 (finding "arguments of converted calls ride along", REFL part): each reflective access
        /// pairs in order with the typed access that replaces it, and its arguments are compared position by position: the
        /// target object (null for a static member) with the typed receiver, SetValue's value with the stored value, and
        /// Invoke's object[] elements (box dropped) with the call's arguments.</summary>
        static string ReflArguments(Hunk h, ClassContext c)
        {
            if (c?.R == null || c.C == null || c.Rules == null) return null;
            var acc = h.Removed.Where(x => c.Rules.Extra("refl-access", MemberKey(x)) != null).ToList();
            var typed = h.Added.Where(x => !IsNeutral(x) && x.Operand.IndexOf("::", StringComparison.Ordinal) > 0 && OtherPartMember(c, x)).ToList();
            if (acc.Count != typed.Count) return "removes " + acc.Count + " reflective access(es) and adds " + typed.Count + " typed one(s)";
            for (int k = 0; k < acc.Count; k++)
            {
                var r = acc[k]; var t = typed[k];
                string at = "'" + r.Indexed + "' -> '" + t.Indexed + "': ";
                var ra = CallArgs(c.RFlow, r, out int rr);
                if (ra == null || rr != 1 || ra.Count < 2) return at + "the reflective access cannot be traced";
                // review round 6 (finding "REFL accepts swapped members in a converted condition"): the k-th reflective access
                // names the member the k-th typed access uses (CheckRefl's name set holds for swapped members too)
                var rName = ReflMemberName(c, ra[0]);
                var tName = Prop(IlParse.MemberName(t.Operand));
                if (rName == null) return at + "the member of the reflective access cannot be traced (an inline GetProperty/GetField/GetMethod by a constant name, or a REFL binding of parity-sigmap.tsv)";
                if (rName != tName) return at + "the reflective access names " + rName + ", the typed access in its position " + tName + " (another member, or members swapped)";
                var objTree = ArgTree(c.RFlow, c.R.Body, ra[1]);
                if (objTree == null) return at + "the target object cannot be traced";
                bool rStatic = IsNullTree(objTree);
                // the typed side: receiver and values
                List<HashSet<int>> ta; int trecv;
                if (t.Op == "ldsfld" || t.Op == "ldsflda") { ta = new List<HashSet<int>>(); trecv = 0; }
                else if (t.Op == "ldfld" || t.Op == "ldflda" || t.Op == "stsfld" || t.Op == "stfld")
                {
                    if (c.CFlow == null || !c.CFlow.Ok) return at + "the typed access cannot be traced";
                    ta = c.CFlow.Popped[t.Index]; trecv = t.Op == "ldfld" || t.Op == "ldflda" || t.Op == "stfld" ? 1 : 0;
                }
                else { ta = CallArgs(c.CFlow, t, out trecv); if (ta == null) return at + "the typed call cannot be traced"; }
                if (rStatic != (trecv == 0)) return at + (rStatic ? "a static member became an instance access" : "an instance member became a static access");
                if (!rStatic)
                {
                    // M1 B9b (gap G-B9-1, part 25's ShrineNames, SRC DeathSoundPatch.cs:416): GetValue takes its target as object;
                    // the typed access casts that same object to the member's declaring type first (an element of a non-generic
                    // IList): exactly one castclass to the owner of the typed member is dropped from the C tree, nothing else
                    var cTree = ArgTree(c.CFlow, c.C.Body, ta[0]);
                    if (cTree != null && cTree.Count > 1 && cTree[cTree.Count - 1].Op == "castclass" && cTree[cTree.Count - 1].Operand == OwnerType(t)) cTree = cTree.Take(cTree.Count - 1).ToList();
                    var w0 = SameExpressionTrees(StripCasts(objTree), cTree, c, "the target object"); if (w0 != null) return at + w0;
                }
                var values = ta.Skip(trecv).ToList();
                switch (c.Rules.Extra("refl-access", MemberKey(r)))
                {
                    case "read":
                        if (values.Count != 0) return at + "a read became an access with arguments";
                        break;
                    case "write":
                        if (ra.Count != 3 || values.Count != 1) return at + "a write becomes a store of exactly one value";
                        { var w1 = SameExpressionTrees(StripBox(ArgTree(c.RFlow, c.R.Body, ra[2])), ArgTree(c.CFlow, c.C.Body, values[0]), c, "the stored value"); if (w1 != null) return at + w1; }
                        break;
                    default:   // invoke
                        {
                            if (ra.Count != 3) return at + "Invoke(object, object[]) expected";
                            var items = ObjectArray(c.RFlow, c.R.Body, ra[2], r.Index);
                            if (items == null) return at + "the Invoke arguments are not an inline object[] (cannot be compared)";
                            if (items.Count != values.Count) return at + "Invoke passes " + items.Count + " argument(s), the typed call " + values.Count;
                            for (int i = 0; i < items.Count; i++)
                            {
                                var w2 = SameExpressionTrees(StripBox(items[i]), ArgTree(c.CFlow, c.C.Body, values[i]), c, "argument " + (i + 1));
                                if (w2 != null) return at + w2;
                            }
                            break;
                        }
                }
            }
            return null;
        }
        /// <summary>Review round 6: the member a reflective access (GetValue/SetValue/Invoke) uses, from its receiver: an
        /// inline lookup whose first String argument is a constant (`t.GetProperty("Ready", S)`), or a cached reflection
        /// field with a REFL binding of parity-sigmap.tsv; null when it cannot be traced (fail closed).</summary>
        static string ReflMemberName(ClassContext c, HashSet<int> receiver)
        {
            var x = Single(c.R.Body, receiver);
            if (x == null) return null;
            if (IsLoad(x) && c.ReflBindings.TryGetValue(x.Operand, out var bound))
            {
                int at = bound.IndexOf("::", StringComparison.Ordinal);
                return at < 0 ? null : Prop(bound.Substring(at + 2).Split('|', ':')[0]);
            }
            if (!IsCallLike(x)) return null;
            var n = NameArg(c.RFlow, c.R.Body, x, c, true);
            return n != null && n.StartsWith("s:", StringComparison.Ordinal) ? n.Substring(2) : null;
        }
        static string SameExpressionTrees(List<IlInstr> rt, List<IlInstr> ct, ClassContext ctx, string what)
        {
            if (rt == null || ct == null) return what + " cannot be traced";
            return Canon(rt, ctx, true) == Canon(ct, ctx, false) ? null : what + " is another expression";
        }
        /// <summary>The tree without its root `box T` (an Invoke/SetValue argument is boxed; the typed one is not).</summary>
        static List<IlInstr> StripBox(List<IlInstr> tree) => tree == null ? null : tree.Count > 0 && tree[tree.Count - 1].Op == "box" ? tree.Take(tree.Count - 1).ToList() : tree;
        static List<IlInstr> StripCasts(List<IlInstr> tree) => tree == null ? null : tree.Count > 0 && (tree[tree.Count - 1].Op == "castclass" || tree[tree.Count - 1].Op == "box") ? tree.Take(tree.Count - 1).ToList() : tree;
        /// <summary>The element trees (by index) of an inline `new object[] { a, b }` (ldc n; newarr Object; (dup; ldc i;
        /// value; stelem.ref)*), an empty array for ldnull or Array.Empty&lt;object&gt;(); null for anything else.</summary>
        static List<List<IlInstr>> ObjectArray(StackFlow flow, IList<IlInstr> body, HashSet<int> set, int outer)
        {
            var x = Single(body, set);
            if (x == null) return null;
            if (x.Op == "ldnull" || (x.Op == "call" && MemberKey(x) == "System.Array::Empty" && x.Operand.EndsWith("<Object>", StringComparison.Ordinal))) return new List<List<IlInstr>>();
            var dups = new List<int>(); int at = x.Index;
            while (body[at].Op == "dup") { dups.Add(at); var pp = flow.Popped[at]; if (pp.Count != 1 || pp[0].Count != 1 || pp[0].First() < 0) return null; at = pp[0].First(); }
            if (body[at].Op != "newarr" || body[at].Operand != "System.Object") return null;
            var items = new SortedDictionary<long, List<IlInstr>>();
            foreach (var dp in dups)
                foreach (var k in flow.Consumers[dp])
                {
                    if (k == outer || dups.Contains(k)) continue;
                    if (body[k].Op != "stelem.ref" || flow.Popped[k].Count != 3) return null;
                    var i = Single(body, flow.Popped[k][1]); var iv = i == null ? null : IlParse.LdcValue(i);
                    var v = ArgTree(flow, body, flow.Popped[k][2]);
                    if (iv == null || v == null) return null;
                    items[iv.Value] = v;
                }
            for (long i = 0; i < items.Count; i++) if (!items.ContainsKey(i)) return null;
            return items.Values.ToList();
        }

        /// <summary>Review round 4 (findings "TRANSITIONAL accepts FindType -> TypeAnyState and swapped names", "the
        /// D-M1-17 TypeIfPresent form fails"): the R members of the rule's pair rows that the hunk removes pair, in order,
        /// with the replacements it adds (a typeof for "typeof"); each pair needs its row, and the arguments are compared by
        /// role: the type names in order, and each ModuleId constant of C with the module of the part name in the same
        /// position of R (R-opt parts.tsv). Review round 5: FindType -> typeof has no row (it dropped the part name, and with
        /// it the presence check); the "typed + Present" form pairs the part with Present's ModuleId (GuardedTypeofs).</summary>
        /// <summary>One lookup of a find-pair / transitional-pair row and the replacement it pairs with: a call, a typeof
        /// ("typeof"), or (review round 5) the guarded typeof of the "typed + Present" form ("ModuleHost::Present?typeof":
        /// A = the Present call, Token = the ldtoken, Pattern = every C instruction of `Present(id) ? typeof(T) : null`).</summary>
        sealed class LookupPair { public IlInstr R, A, Token; public string CMember; public HashSet<int> Pattern; }
        static List<LookupPair> PairList(Hunk h, ClassContext c, string rule, out string why)
        {
            why = null;
            var rem = h.Removed.Where(x => IsCall(x) && c.Rules.PairR(rule, MemberKey(x))).ToList();
            var removedTokens = h.Removed.Where(x => x.Op == "ldtoken").Select(x => x.Operand).ToList();
            var guarded = rule == "find-pair" ? GuardedTypeofs(h, c) : new List<(IlInstr Present, IlInstr Token, HashSet<int> Pattern)>();
            var byPresent = guarded.ToDictionary(g => g.Present.Index);
            var guardedTokens = new HashSet<int>(guarded.Select(g => g.Token.Index));
            var add = new List<LookupPair>();
            foreach (var x in h.Added)
            {
                if (byPresent.TryGetValue(x.Index, out var g)) { add.Add(new LookupPair { A = x, Token = g.Token, Pattern = g.Pattern, CMember = MemberKey(x) + "?typeof" }); continue; }
                if (guardedTokens.Contains(x.Index)) continue;
                if (IsCall(x) && c.Rules.PairC(rule, MemberKey(x))) add.Add(new LookupPair { A = x, CMember = MemberKey(x) });
                else if (x.Op == "ldtoken" && c.Rules.PairC(rule, "typeof")) { if (removedTokens.Remove(x.Operand)) continue; add.Add(new LookupPair { A = x, Token = x, CMember = "typeof" }); }
            }
            if (rem.Count != add.Count) { why = "removes " + rem.Count + " lookup(s) and adds " + add.Count + " replacement(s) of " + rule + " rows; each lookup pairs, in order, with the replacement its row names"; return null; }
            for (int k = 0; k < rem.Count; k++) add[k].R = rem[k];
            return add;
        }
        /// <summary>Review round 5 (finding "FIND accepts PackParts.FindType(part, type) -> typeof(T), which drops the presence
        /// check"): the "typed + Present" form of migration design 2.3 as one checked conversion. `ModuleHost.Present(id) ?
        /// typeof(T) : null` compiles to exactly `ldc id; call Present; brtrue Lt; ldnull; br Le; Lt: ldtoken T; call
        /// GetTypeFromHandle; Le:` (or `brfalse Ln; ldtoken T; call GetTypeFromHandle; br Le; Ln: ldnull; Le:`): T only
        /// when the module is present, null otherwise, as PackParts.FindType. Each Present call of the hunk that heads such
        /// a pattern (all its instructions in the hunk) is returned with its ldtoken and the pattern's C indices. The
        /// inverted form (typeof when absent) and the guard-statement form (`if (Present(id)) x = typeof(T);`) are not one
        /// (fail closed; deviation B1R5-4).</summary>
        public static List<(IlInstr Present, IlInstr Token, HashSet<int> Pattern)> GuardedTypeofs(Hunk h, ClassContext c)
        {
            var list = new List<(IlInstr, IlInstr, HashSet<int>)>();
            if (c?.C == null) return list;
            var body = c.C.Body;
            var inHunk = new HashSet<int>(h.Added.Select(x => x.Index));
            foreach (var p in h.Added.Where(x => x.Op == "call" && MemberKey(x) == "TwinCells.Platform.ModuleHost::Present"))
            {
                int i = p.Index;
                if (i < 1 || i + 6 > body.Count || !IlParse.LdcValue(body[i - 1]).HasValue) continue;
                var b = body[i + 1];
                if (b.Targets == null || b.Targets.Length != 1) continue;
                bool onTrue = b.Op == "brtrue" || b.Op == "brtrue.s", onFalse = b.Op == "brfalse" || b.Op == "brfalse.s";
                if (!onTrue && !onFalse) continue;
                IlInstr nul, br, tok, gt; int end = i + 6;
                if (onTrue) { nul = body[i + 2]; br = body[i + 3]; tok = body[i + 4]; gt = body[i + 5]; if (b.Targets[0] != tok.Index) continue; }
                else { tok = body[i + 2]; gt = body[i + 3]; br = body[i + 4]; nul = body[i + 5]; if (b.Targets[0] != nul.Index) continue; }
                if (nul.Op != "ldnull" || tok.Op != "ldtoken" || !IsTypeofCall(gt) || !(br.Op == "br" || br.Op == "br.s") || br.Targets == null || br.Targets.Length != 1 || br.Targets[0] != end) continue;
                var set = new HashSet<int>(Enumerable.Range(i - 1, end - (i - 1)));
                if (!set.All(inHunk.Contains)) continue;
                list.Add((p, tok, set));
            }
            return list;
        }
        /// <summary>Review round 5: the instructions each pair of a TRANSITIONAL or FIND hunk compared (ArgumentHunks): the
        /// lookup and the producers of its arguments; the replacement and the producers of its arguments (or its typeof, or
        /// the whole guarded pattern).</summary>
        public static IEnumerable<Compared> PairCompared(Hunk h, ClassContext c, string rule)
        {
            if (c?.Rules == null || c.R == null || c.C == null || c.RFlow == null || c.CFlow == null) yield break;
            var list = PairList(h, c, rule, out _);
            if (list == null) yield break;
            foreach (var p in list)
            {
                var k = new Compared();
                k.R.Add(p.R.Index);
                var ra = CallArgs(c.RFlow, p.R, out _);
                if (ra != null) foreach (var set in ra) foreach (var i in set) if (i >= 0) k.R.Add(i);
                if (p.Pattern != null) k.C.UnionWith(p.Pattern);
                else if (p.CMember == "typeof") { k.C.Add(p.A.Index); if (p.A.Index + 1 < c.C.Body.Count && IsTypeofCall(c.C.Body[p.A.Index + 1])) k.C.Add(p.A.Index + 1); }
                else
                {
                    k.C.Add(p.A.Index);
                    var ca = CallArgs(c.CFlow, p.A, out _);
                    if (ca != null) foreach (var set in ca) foreach (var i in set) if (i >= 0) k.C.Add(i);
                }
                yield return k;
            }
        }

        static string Pairs(Hunk h, ClassContext c, string rule)
        {
            if (c?.Rules == null || c.R == null || c.C == null) return "no reviewed rules or no alignment";
            var list = PairList(h, c, rule, out var lw);
            if (list == null) return lw;
            foreach (var p in list)
            {
                IlInstr r = p.R, a = p.A;
                string cm = p.CMember;
                bool typed = cm == "typeof" || p.Pattern != null;
                var row = c.Rules.Pairs(rule, MemberKey(r)).Where(q => q.C == cm).Select(q => (q.RRoles, q.CRoles)).FirstOrDefault();
                if (row.RRoles == null) return "no " + rule + " row maps " + MemberKey(r) + " to " + cm + (cm == "typeof" && MemberKey(r) == "CoopPackRuntime.PackParts::FindType"
                    ? " (FindType is null when its part is absent: the typed form is `ModuleHost.Present(id) ? typeof(T) : null`, migration design 2.3)" : " (D-M1-17 keeps FindType and the AppDomain scans apart)");
                var rv = RoleValues(c.RFlow, c.R.Body, r, row.RRoles, true, out var rw); if (rv == null) return "'" + r.Indexed + "': " + rw;
                List<(string Role, string Value)> cv;
                if (cm == "typeof") cv = new List<(string, string)> { ("type", a.Operand) };
                else if (p.Pattern != null)
                {
                    // the guarded typeof: the ModuleId of Present and the token, in the row's C role order
                    var pa = CallArgs(c.CFlow, a, out _);
                    var mod = pa == null || pa.Count != 1 ? null : Single(c.C.Body, pa[0]);
                    var mv = mod == null ? null : IlParse.LdcValue(mod);
                    if (mv == null) return "'" + a.Indexed + "': the ModuleId of Present is not a constant";
                    cv = new List<(string, string)>();
                    foreach (var role in row.CRoles.Split(',')) cv.Add(role == "module" ? ("module", mv.Value.ToString(CultureInfo.InvariantCulture)) : (role, p.Token.Operand));
                }
                else { cv = RoleValues(c.CFlow, c.C.Body, a, row.CRoles, false, out var cw); if (cv == null) return "'" + a.Indexed + "': " + cw; }
                var rTypes = rv.Where(v => v.Role == "type").Select(v => typed ? TypeNameOfString(v.Value) : v.Value).ToList();
                var cTypes = cv.Where(v => v.Role == "type").Select(v => v.Value).ToList();
                if (!rTypes.SequenceEqual(cTypes, StringComparer.Ordinal)) return "'" + r.Indexed + "' looks up [" + string.Join(",", rTypes) + "], '" + a.Indexed + "' names [" + string.Join(",", cTypes) + "] (in order)";
                // FIND and TRANSITIONAL are cross-part conversions (infra.md 4.4, D-M1-17): the type is a type of a part
                // (R-opt type-origin.tsv); a legacy type name is NAME's business (its exact name-string rows)
                foreach (var tn in rv.Where(v => v.Role == "type").Select(v => TypeNameOfString(v.Value).Split('/')[0]))
                    if (c.RTypeOrigins == null || !c.RTypeOrigins.TryGetValue(tn, out var to) || !to.StartsWith("parts/", StringComparison.Ordinal))
                        return "the type name \"" + tn + "\" is no type of a part (R-opt type-origin.tsv): " + rule + " converts cross-part lookups only";
                var rParts = rv.Where(v => v.Role == "part").Select(v => v.Value).ToList();
                var cMods = cv.Where(v => v.Role == "module").Select(v => v.Value).ToList();
                if (cMods.Count > 0)
                {
                    if (cMods.Count != rParts.Count) return "'" + a.Indexed + "' takes " + cMods.Count + " ModuleId(s) for " + rParts.Count + " part name(s)";
                    for (int i = 0; i < cMods.Count; i++)
                    {
                        if (c.PartNumbers == null || !c.PartNumbers.TryGetValue(rParts[i], out var nn)) return "the part name \"" + rParts[i] + "\" is no Alpha2 part of R-opt parts.tsv";
                        if (nn.ToString(CultureInfo.InvariantCulture) != cMods[i]) return "the part name \"" + rParts[i] + "\" is module " + nn + ", '" + a.Indexed + "' takes ModuleId " + cMods[i];
                    }
                }
            }
            return null;
        }
        /// <summary>The role values of a call: R = its String parameters, C = its ModuleId and String parameters, in order;
        /// every other parameter must be a constant. Null (and why) when the roles do not fit or a value is no constant.</summary>
        static List<(string Role, string Value)> RoleValues(StackFlow flow, IList<IlInstr> body, IlInstr call, string roles, bool r, out string why)
        {
            why = null;
            var ps = IlParse.ParamTypes(call.Operand);
            var a = CallArgs(flow, call, out int recv);
            if (a == null) { why = "the arguments cannot be traced"; return null; }
            var rl = roles.Split(',');
            var list = new List<(string, string)>(); int ri = 0;
            for (int k = 0; k < ps.Count; k++)
            {
                var x = Single(body, a[recv + k]);
                bool roleParam = ps[k] == "String" || (!r && ps[k] == "TwinCells.Platform.ModuleId");
                if (!roleParam)
                {
                    if (x == null || !(IlParse.LdcValue(x).HasValue || x.Op == "ldnull")) { why = "parameter " + (k + 1) + " (" + ps[k] + ") is not a constant"; return null; }
                    continue;
                }
                if (ri >= rl.Length) { why = "the row's roles (" + roles + ") do not fit the signature"; return null; }
                var role = rl[ri++];
                string v = role == "module" ? (x == null ? null : IlParse.LdcValue(x)?.ToString(CultureInfo.InvariantCulture)) : (x == null ? null : IlParse.LdstrValue(x));
                if (v == null || (role == "module") != (ps[k] == "TwinCells.Platform.ModuleId")) { why = "parameter " + (k + 1) + " (" + role + ") is not a constant " + (role == "module" ? "ModuleId" : "string"); return null; }
                list.Add((role, v));
            }
            if (ri != rl.Length) { why = "the row's roles (" + roles + ") do not fit the signature"; return null; }
            return list;
        }

        /// <summary>Review round 4 (finding "arguments ride along", CTX part): the ModuleContext field is a field of the
        /// part's own type (another part's context is another data root).</summary>
        static string CheckCtx(Hunk h, ClassContext c)
        {
            foreach (var x in h.Added.Where(x => IsLoad(x) && FieldType(x) == ModuleContextType))
                if (!OwnPartType(c, OwnerType(x))) return "reads the ModuleContext field " + MemberKey(x) + ", which is not a field of a type of this part";
            return null;
        }
        static bool OwnPartType(ClassContext c, string owner)
        {
            if (c?.COrigins == null || owner == null || c.ModuleIdValue <= 0) return false;
            if (!c.COrigins.TryGetValue(owner.Split('/')[0], out var o) || !o.StartsWith("parts/", StringComparison.Ordinal) || o.Contains("+")) return false;
            return int.TryParse(o.Substring(6, Math.Min(2, o.Length - 6)), NumberStyles.None, CultureInfo.InvariantCulture, out var nn) && nn == c.ModuleIdValue;
        }

        /// <summary>Review round 4 (findings "ILREAD reads another method's IL", "ILREAD cannot explain the SRC `?.` form"):
        /// the hunk removes exactly `GetMethodBody().GetILAsByteArray()` or its null-conditional form (`dup; brtrue L;
        /// pop; ldnull; br E; L: GetILAsByteArray; E:`) and adds exactly `IlBytes.Get`, and the MethodBase is the same
        /// expression on both sides.</summary>
        static string CheckIlread(Hunk h, ClassContext c)
        {
            const string Gmb = "System.Reflection.MethodBase::GetMethodBody", Gil = "System.Reflection.MethodBody::GetILAsByteArray";
            var r = h.Removed; var a = h.Added;
            if (a.Count != 1 || !In(c, "ilread-added", a[0])) return "adds other than one IlBytes::Get";
            if (r.Count < 2 || !In(c, "ilread-removed", r.FirstOrDefault()) || !In(c, "ilread-removed", r.LastOrDefault()) || MemberKey(r[0]) != Gmb || MemberKey(r[r.Count - 1]) != Gil) return "removes other than GetMethodBody() ... GetILAsByteArray()";
            bool plain = r.Count == 2;
            bool nullConditional = r.Count == 7 && r[1].Op == "dup" && (r[2].Op == "brtrue" || r[2].Op == "brtrue.s") && r[2].Targets.Length == 1 && r[2].Targets[0] == r[6].Index &&
                                   r[3].Op == "pop" && r[4].Op == "ldnull" && (r[5].Op == "br" || r[5].Op == "br.s") && r[5].Targets.Length == 1 && r[5].Targets[0] == r[6].Index + 1;
            if (!plain && !nullConditional) return "removes other than GetMethodBody().GetILAsByteArray() or its ?. form";
            var ra = CallArgs(c?.RFlow, r[0], out int rr); var ca = CallArgs(c?.CFlow, a[0], out int cr);
            if (ra == null || ca == null || rr != 1 || ra.Count != 1 || cr != 0 || ca.Count != 1) return "the MethodBase cannot be traced";
            return SameExpressionTrees(ArgTree(c.RFlow, c.R.Body, ra[0]), ArgTree(c.CFlow, c.C.Body, ca[0]), c, "the MethodBase whose IL is read");
        }
        /// <summary>Review finding "REFL accepts a read turned into a write": every reflective read (refl-access 'read')
        /// becomes a typed read (ldsfld, ldfld, a get_ call), every write a typed write (stsfld, stfld, a set_ call), every
        /// invoke a call; and the typed member belongs to the reflected type: a typeof the hunk removes, the type a HELPER
        /// binding of parity-sigmap.tsv names for a removed Type field, or a type that a find-lookup of the method with a
        /// constant name resolved; when none is known the hunk is unexplained (MANUAL).</summary>
        static string ReflDirection(Hunk h, ClassContext ctx, Func<IlInstr, bool> otherClassAllows = null)
        {
            int rr = h.Removed.Count(x => ctx?.Rules?.Extra("refl-access", MemberKey(x)) == "read");
            int rw = h.Removed.Count(x => ctx?.Rules?.Extra("refl-access", MemberKey(x)) == "write");
            int ri = h.Removed.Count(x => ctx?.Rules?.Extra("refl-access", MemberKey(x)) == "invoke");
            if (rr + rw + ri == 0) return null;
            var owners = new HashSet<string>(h.Removed.Where(x => x.Op == "ldtoken").Select(x => x.Operand), StringComparer.Ordinal);
            // review round 4: the owner of a REFL binding's member (a cached reflection field)
            foreach (var f in h.Removed.Where(x => IsLoad(x) && ctx != null && ctx.ReflBindings.ContainsKey(x.Operand)))
                owners.Add(IlParse.Owner(ctx.ReflBindings[f.Operand] + "|"));
            if (owners.Count == 0)
            {
                foreach (var f in h.Removed.Where(x => (x.Op == "ldsfld" || x.Op == "ldfld") && x.Operand.EndsWith(":System.Type", StringComparison.Ordinal)))
                    if (ctx?.HelperTypes != null && ctx.HelperTypes.TryGetValue(f.Operand, out var bound)) owners.Add(bound);
                if (owners.Count == 0 && ctx?.R != null)
                    foreach (var look in ctx.R.Body.Where(x => IsCall(x) && In(ctx, "find-lookup", x)))
                    {
                        var a = CallArgs(ctx.RFlow, look, out int recv);
                        var ps = IlParse.ParamTypes(look.Operand);
                        if (a == null) { if (look.Index > 0 && ctx.R.Body[look.Index - 1].Op == "ldstr") owners.Add(TypeNameOfString(IlParse.LdstrValue(ctx.R.Body[look.Index - 1]))); continue; }
                        for (int k = 0; k < ps.Count; k++)
                            if (ps[k] == "String") foreach (var p in a[recv + k]) if (p >= 0 && ctx.R.Body[p].Op == "ldstr") owners.Add(TypeNameOfString(IlParse.LdstrValue(ctx.R.Body[p])));
                    }
                if (owners.Count == 0) return "the reflected type is not known (no typeof removed, no HELPER Type binding, no FIND or TRANSITIONAL lookup in the method)";
            }
            int ar = 0, aw = 0, ai = 0;
            foreach (var x in h.Added)
            {
                if (IsNeutral(x) || Regex.IsMatch(x.Text, @"^(castclass|isinst|unbox\.any|unbox|box) ") || x.Operand.IndexOf("::", StringComparison.Ordinal) < 0) continue;
                if (otherClassAllows != null && otherClassAllows(x)) continue;
                var member = IlParse.MemberName(x.Operand);
                if (x.Op == "ldsfld" || x.Op == "ldfld" || x.Op == "ldsflda" || x.Op == "ldflda") ar++;
                else if (x.Op == "stsfld" || x.Op == "stfld") aw++;
                else if (member.StartsWith("get_", StringComparison.Ordinal)) ar++;
                else if (member.StartsWith("set_", StringComparison.Ordinal)) aw++;
                else ai++;
                if (owners.Count > 0 && !owners.Contains(IlParse.Owner(x.Operand)))
                    return "typed access to " + IlParse.Owner(x.Operand) + "::" + member + ", but the removed reflection looked in " + string.Join(", ", owners.OrderBy(o => o, StringComparer.Ordinal));
            }
            if (ar != rr || aw != rw || ai != ri)
                return "reflective reads/writes/invokes " + rr + "/" + rw + "/" + ri + " become typed " + ar + "/" + aw + "/" + ai + " (a read stays a read, a write a write)";
            return null;
        }
        static string CheckName(Hunk h, ClassContext c)
        {
            var strings = new HashSet<string>(h.Removed.Select(IlParse.LdstrValue).Where(v => v != null).Select(v => v.Replace('+', '/')), StringComparer.Ordinal);
            var removedTokens = new HashSet<string>(h.Removed.Where(x => x.Op == "ldtoken").Select(x => x.Operand), StringComparer.Ordinal);
            var added = h.Added.Where(x => x.Op == "ldtoken").Select(x => x.Operand).ToList();
            if (added.Count == 0) return "no typeof added";
            foreach (var t in added) if (!strings.Contains(t) && !removedTokens.Contains(t)) return "typeof(" + t + ") does not replace a removed name string";
            if (!h.Removed.Any(x => x.Op == "ldstr")) return "no type-name string removed";
            return NamePairs(h, c);
        }
        /// <summary>Review round 7 (finding "NAME accepts two typeof conversions with their types swapped": the checks above
        /// test each added typeof against the SET of removed names, and Coalesce merges two neighbouring conversions): the
        /// removed name lookups (name-lookup rows, in order) pair one to one, in order, with the typeofs the hunk adds, as
        /// FIND's and TRANSITIONAL's lookups do (Pairs). An added typeof whose type a removed typeof of the hunk also names is
        /// code both sides share (the gap of a merged hunk, a kept `typeof(ModEntry)`), and the guarded typeof of FIND's
        /// "typed + Present" form is FIND's; neither is a replacement. Each pair: the lookup's name is a constant string with a
        /// name-string row, and its full type name (TypeNameOfString) is exactly the typeof's type.</summary>
        static string NamePairs(Hunk h, ClassContext c)
        {
            if (c?.Rules == null || c.R == null || c.RFlow == null || !c.RFlow.Ok) return "NAME: the lookups cannot be paired (no reviewed rules or no stack flow)";
            var lookups = h.Removed.Where(x => IsCall(x) && In(c, "name-lookup", x)).ToList();
            var removedTokens = h.Removed.Where(x => x.Op == "ldtoken").Select(x => x.Operand).ToList();
            var guarded = new HashSet<int>(GuardedTypeofs(h, c).Select(g => g.Token.Index));
            var typeofs = new List<IlInstr>();
            foreach (var x in h.Added.Where(x => x.Op == "ldtoken"))
            {
                if (guarded.Contains(x.Index)) continue;
                if (removedTokens.Remove(x.Operand)) continue;
                typeofs.Add(x);
            }
            if (lookups.Count != typeofs.Count)
                return "removes " + lookups.Count + " name lookup(s) and adds " + typeofs.Count + " typeof(s); NAME pairs each lookup, in order, with the typeof that replaces it";
            for (int k = 0; k < lookups.Count; k++)
            {
                var n = NameArg(c.RFlow, c.R.Body, lookups[k], c, true);
                if (n == null || !n.StartsWith("s:", StringComparison.Ordinal)) return "the name of '" + lookups[k].Indexed + "' is not a constant string";
                var name = n.Substring(2);
                if (!c.Rules.Has("name-string", name)) return "\"" + name + "\" is no name-string row (build/gates/parity-rules.tsv)";
                if (TypeNameOfString(name) != typeofs[k].Operand)
                    return "the lookup '" + lookups[k].Indexed + "' names \"" + name + "\", the typeof in its position '" + typeofs[k].Indexed + "' (another type, or types swapped)";
            }
            return null;
        }
        /// <summary>Every typeof the hunk adds names exactly the type a removed name string looked up (PackParts.FindType,
        /// Assembly.GetType and Type.GetType take full names: '+' for nesting, an optional ", Assembly" suffix), or a
        /// removed typeof.</summary>
        static string TypeofsNamed(Hunk h)
        {
            var strings = new HashSet<string>(h.Removed.Select(IlParse.LdstrValue).Where(v => v != null).Select(TypeNameOfString), StringComparer.Ordinal);
            var removedTokens = new HashSet<string>(h.Removed.Where(x => x.Op == "ldtoken").Select(x => x.Operand), StringComparer.Ordinal);
            foreach (var t in h.Added.Where(x => x.Op == "ldtoken").Select(x => x.Operand))
            {
                if (removedTokens.Contains(t)) continue;
                if (!strings.Contains(t)) return "typeof(" + t + ") is not the type a removed name string looked up (full names must be equal)";
            }
            return null;
        }
        static string TypeNameOfString(string s) { int comma = s.IndexOf(','); return (comma >= 0 ? s.Substring(0, comma) : s).Trim().Replace('+', '/'); }
        static string CheckFind(Hunk h, ClassContext c) => TypeofsNamed(h);

        /// <summary>Review round 3 (finding "GATE treats any type named *Gate or *Breaker as an old fault gate"): the gate
        /// members the hunk removes (members of a gate-type, in order) pair one to one with the FaultGate members it adds,
        /// each pair named by a gate-member row; a field of a gate type pairs with the same field (owner and name) typed
        /// TwinCells.Platform.FaultGate. M1 B2c (gap G-B2-1, the reviewed member map): the rows name exact members with
        /// their signatures (GateKey: FaultGate.Fail has four overloads), so a converted site keeps its return shape; a
        /// row "C member conv.&lt;x&gt;" requires that the C member's result goes only into one added conv.&lt;x&gt; (an
        /// Int32 count from FaultGate.Faults), and no other conversion rides along. A FaultGate constructor that replaces an
        /// old gate's constructor takes (a) as its FaultPolicy argument exactly the ldsfld of the FaultPolicies member the
        /// old type's gate-policy row names (the B2a policy form: one listed member, no thresholds), and (b) as its owner a
        /// single ldstr, the same instruction as the old constructor's String argument when the old gate had a name.</summary>
        static string CheckGateMap(Hunk h, ClassContext c)
        {
            var gate = Rule("GATE");
            bool GateFieldRef(IlInstr x, bool removed) => IsFieldOp(x) && (removed ? c.Rules.Has("gate-type", FieldType(x)) && !c.Rules.Has("gate-type", OwnerType(x))
                                                                                     : FieldType(x) == FaultGateType && OwnerType(x) != FaultGateType);
            // M1 B5b: the retyped instructions (GateRetyped) pair in order, same opcode, the R operand retyped; the rest of the
            // hunk is the member map below
            var rRet = h.Removed.Where(x => GateRetyped(x, c, true) && !GateFieldRef(x, true)).ToList();
            var cRet = h.Added.Where(x => GateRetyped(x, c, false) && !GateFieldRef(x, false)).ToList();
            if (rRet.Count != cRet.Count) return "removes " + rRet.Count + " and adds " + cRet.Count + " instruction(s) that name a gate type inside a generic argument, an array or a signature (retyped one to one expected)";
            for (int i = 0; i < rRet.Count; i++)
                if (rRet[i].Op != cRet[i].Op || Retype(rRet[i].Operand, c.Rules) != cRet[i].Operand) return "'" + rRet[i].Indexed + "' becomes '" + cRet[i].Indexed + "' (the same instruction with the gate type retyped TwinCells.Platform.FaultGate expected)";
            var rAll = h.Removed.Where(x => gate.RemovedRole(x, c) == Role.Anchor).Except(rRet).ToList();
            var cAll = h.Added.Where(x => gate.AddedRole(x, c) == Role.Anchor).Except(cRet).ToList();
            // a hunk of retyped instructions only changes nothing else (no constant or argument rides along: the array size of
            // `new[]{..}` stays the matched one)
            if (rRet.Count > 0 && rAll.Count == 0 && cAll.Count == 0 && (h.Removed.Count != rRet.Count || h.Added.Count != cRet.Count))
                return "a hunk that retypes a gate type also changes other instructions";
            var rf = rAll.Where(x => GateFieldRef(x, true)).ToList(); var cf = cAll.Where(x => GateFieldRef(x, false)).ToList();
            if (rf.Count != cf.Count) return "removes " + rf.Count + " and adds " + cf.Count + " gate-typed field reference(s)";
            for (int i = 0; i < rf.Count; i++)
                if (rf[i].Op != cf[i].Op || MemberKey(rf[i]) != MemberKey(cf[i])) return "the gate field '" + rf[i].Indexed + "' becomes '" + cf[i].Indexed + "' (same field, typed FaultGate, expected)";
            // M1 B8a (gap G2-B8-1, the reviewed Sink form): the set_Sink calls of the hunk are no member pair; each must be the
            // third instruction of `dup; ldsfld <sink>; callvirt FaultGate::set_Sink` right after a converted constructor whose old
            // gate type has a gate-sink row naming <sink> (CheckGateSinks below)
            var sinkSets = cAll.Where(IsSetSink).ToList();
            var rm = rAll.Except(rf).ToList(); var cm = cAll.Except(cf).Except(sinkSets).ToList();
            if (rm.Count != cm.Count) return "removes " + rm.Count + " gate member(s) and adds " + cm.Count + " FaultGate member(s); GATE maps each member one to one (gate-member rows)";
            var sinkWhy = CheckGateSinks(h, c, rm, cm, sinkSets);
            if (sinkWhy != null) return sinkWhy;
            var convs = new HashSet<int>();
            for (int i = 0; i < rm.Count; i++)
            {
                var rk = GateKey(rm[i]); var ck = GateKey(cm[i]);
                var want = c.Rules.Extra("gate-member", rk);
                if (want == null) return "no gate-member row maps " + rk;
                var w = want.Split(' ');
                if (w[0] != ck) return "gate-member maps " + rk + " to " + want + ", the hunk adds " + ck;
                if (w.Length > 1)
                {
                    var consumers = c.CFlow != null && c.CFlow.Ok && cm[i].Index < c.CFlow.Consumers.Length ? c.CFlow.Consumers[cm[i].Index] : null;
                    var conv = consumers != null && consumers.Count == 1 ? h.Added.FirstOrDefault(y => y.Index == consumers.First()) : null;
                    if (conv == null || conv.Op != w[1]) return "gate-member maps " + rk + " to " + want + ": the result of '" + cm[i].Indexed + "' must go only into an added " + w[1];
                    convs.Add(conv.Index);
                }
                if (cm[i].Op == "newobj" && IlParse.MemberName(cm[i].Operand) == ".ctor" && IlParse.ParamTypes(cm[i].Operand).Contains(FaultPolicyType))
                {
                    var why = GateCtor(rm[i], cm[i], c);
                    if (why != null) return why;
                }
            }
            // a conversion of a FaultGate member's result that no row asks for (NeutralRule lets it through as a gate
            // conversion; this is the row check)
            foreach (var x in h.Added)
                if (x.Op.StartsWith("conv.", StringComparison.Ordinal) && !convs.Contains(x.Index) && IsGateConversion(x, c, h.Added)) return "added '" + x.Indexed + "' converts a FaultGate result that no gate-member row converts";
            return null;
        }
        const string FaultPolicyType = "TwinCells.Platform.FaultPolicy";
        const string SetSinkOperand = FaultGateType + "::set_Sink|Void(System.Action`1<String>)";
        static bool IsSetSink(IlInstr x) => x.Op == "callvirt" && x.Operand == SetSinkOperand;
        /// <summary>M1 B8a: a field a gate-sink row names (the line sink of a converted logging gate).</summary>
        static bool IsGateSink(ClassContext c, string memberKey) => c?.Rules != null && memberKey != null && c.Rules.All("gate-sink").Any(kv => kv.Value == memberKey);
        /// <summary>M1 B8a (gap G2-B8-1 of offline verification; the reviewed Sink form): an old gate type whose Fail(Exception)
        /// logged through its part (SRC CoopLobby/LobbyCore.cs:70, LobbyCore.Warn) has a gate-sink row naming the sink field that
        /// carries the same lines into FaultGate.Fail(Exception) (FaultGate.Sink). The constructor of such a gate converts only
        /// as `newobj FaultGate::.ctor(String, FaultPolicy); dup; ldsfld &lt;that field&gt;; callvirt FaultGate::set_Sink`, the
        /// three instructions right after the constructor in the C body and all added by the hunk (a conversion without them
        /// drops the part's fault lines: fail closed); a constructor of a gate type without a gate-sink row gets no Sink; every
        /// added set_Sink and every added dup of the hunk belongs to one such triple.</summary>
        static string CheckGateSinks(Hunk h, ClassContext c, List<IlInstr> rm, List<IlInstr> cm, List<IlInstr> sinkSets)
        {
            var body = c.C.Body;
            var added = new HashSet<int>(h.Added.Select(x => x.Index));
            var used = new HashSet<int>();
            for (int i = 0; i < rm.Count && i < cm.Count; i++)
            {
                if (cm[i].Op != "newobj" || IlParse.MemberName(cm[i].Operand) != ".ctor" || OwnerType(cm[i]) != FaultGateType) continue;
                var sink = c.Rules.Extra("gate-sink", OwnerType(rm[i]));
                int k = cm[i].Index;
                bool triple = k + 3 < body.Count && body[k + 1].Op == "dup" && body[k + 2].Op == "ldsfld" && IsSetSink(body[k + 3]) &&
                              added.Contains(k + 1) && added.Contains(k + 2) && added.Contains(k + 3);
                if (sink == null)
                {
                    if (triple) return "the gate " + OwnerType(rm[i]) + " has no gate-sink row; '" + cm[i].Indexed + "' gets a Sink";
                    continue;
                }
                if (!triple) return "the gate " + OwnerType(rm[i]) + " logged its faults through its part (gate-sink row " + sink + "); '" + cm[i].Indexed + "' must be followed by dup; ldsfld " + sink + "; callvirt FaultGate::set_Sink";
                if (MemberKey(body[k + 2]) != sink) return "the gate " + OwnerType(rm[i]) + "'s Sink is " + sink + " (gate-sink row); '" + cm[i].Indexed + "' gets '" + body[k + 2].Indexed + "'";
                used.Add(k + 1); used.Add(k + 2); used.Add(k + 3);
            }
            foreach (var s in sinkSets)
                if (!used.Contains(s.Index)) return "added '" + s.Indexed + "' is not the Sink of a converted gate constructor (dup; ldsfld <gate-sink>; callvirt set_Sink)";
            foreach (var x in h.Added)
                if (x.Op == "dup" && !used.Contains(x.Index)) return "added '" + x.Indexed + "' belongs to no gate Sink assignment";
                else if (x.Op == "ldsfld" && IsGateSink(c, MemberKey(x)) && !used.Contains(x.Index)) return "added '" + x.Indexed + "' reads a gate sink outside a converted gate constructor";
            return null;
        }
        /// <summary>M1 B5b (false reject found by part 03, CoopDiagHooks.Counters: `new[]{FrameGate, ..}.Where(g => g.Tripped)
        /// .Select(g => g.Name)`): an old gate retyped FaultGate is retyped wherever the compiler names its type, not only in
        /// the gate's members and fields: an array of gates (newarr), a generic argument (Func`2&lt;Gate,Boolean&gt;,
        /// Enumerable.Where&lt;Gate&gt;), a lambda's parameter (ldftn &lt;Counters&gt;b__#_0|Boolean(Gate)) and the cached
        /// delegate field of that lambda. Retype replaces every whole type token of a gate-type row that is not a member's
        /// owner ("Gate::Member" stays: the gate-member map converts those) by TwinCells.Platform.FaultGate.</summary>
        public static string Retype(string s, ParityRules rules)
        {
            if (s == null || rules == null) return s;
            foreach (var kv in rules.All("gate-type"))
                s = Regex.Replace(s, @"(?<=^|[<,(\[|]|(?<!:):)" + Regex.Escape(kv.Key) + @"(?=$|[>,)\[\]&*|])", FaultGateType);
            return s;
        }
        /// <summary>M1 B5b: an instruction whose operand names an old gate type outside a member's owner (removed side), or
        /// FaultGate there (added side): the retyped instructions of a GATE hunk (CheckGateMap pairs them).</summary>
        static bool GateRetyped(IlInstr x, ClassContext c, bool removed)
        {
            if (c?.Rules == null || x.Targets != null || x.Local >= 0 || x.Operand.Length == 0) return false;
            if (removed) return Retype(x.Operand, c.Rules) != x.Operand;
            return Regex.IsMatch(x.Operand, @"(?<=^|[<,(\[|]|(?<!:):)" + Regex.Escape(FaultGateType) + @"(?=$|[>,)\[\]&*|])");
        }
        /// <summary>A gate-member key: the operand with the owner's generic arguments dropped ("Owner::Name|Sig", a field
        /// "Owner::name:Type").</summary>
        public static string GateKey(IlInstr x)
        {
            var owner = IlParse.Owner(x.Operand);
            return owner.Length == 0 ? x.Operand : StripGenerics(owner) + x.Operand.Substring(owner.Length);
        }
        /// <summary>A member a gate-policy row names (FaultPolicies::Standard, ...).</summary>
        static bool IsGatePolicy(ClassContext c, string memberKey) => c?.Rules != null && memberKey != null && c.Rules.All("gate-policy").Any(kv => kv.Value == memberKey);
        /// <summary>An added conv.* whose only input is an added FaultGate member call of the hunk, for a gate-member row
        /// "C member conv.&lt;x&gt;" (NeutralRule's exception; CheckGateMap pairs it with its row).</summary>
        public static bool IsGateConversion(IlInstr x, ClassContext c, List<IlInstr> added)
        {
            if (!x.Op.StartsWith("conv.", StringComparison.Ordinal) || c?.Rules == null || c.CFlow == null || !c.CFlow.Ok || x.Index >= c.CFlow.Popped.Length) return false;
            var p = c.CFlow.Popped[x.Index];
            if (p.Count != 1 || p[0].Count != 1) return false;
            var prod = added.FirstOrDefault(y => y.Index == p[0].First());
            if (prod == null || !IsCall(prod) || OwnerType(prod) != FaultGateType) return false;
            var ck = GateKey(prod) + " " + x.Op;
            return c.Rules.All("gate-member").Any(kv => kv.Value == ck);
        }
        /// <summary>The constructor pair of a gate conversion (CheckGateMap): the policy argument and the owner argument.</summary>
        static string GateCtor(IlInstr r, IlInstr cm, ClassContext c)
        {
            var oldType = OwnerType(r);
            var policy = c.Rules.Extra("gate-policy", oldType);
            if (policy == null) return "no gate-policy row names the FaultPolicies member of " + oldType;
            var args = CallArgs(c.CFlow, cm, out int recv);
            if (args == null) return "the arguments of '" + cm.Indexed + "' cannot be traced";
            var pol = ArgOfType(args, recv, cm, FaultPolicyType, 0);
            var body = c.C.Body;
            IlInstr Single(HashSet<int> set, IList<IlInstr> b) => set != null && set.Count == 1 && set.First() >= 0 && set.First() < b.Count ? b[set.First()] : null;
            var pi = Single(pol, body);
            if (pi == null || pi.Op != "ldsfld" || MemberKey(pi) != policy)
                return "the gate " + oldType + " has the policy " + policy + " (gate-policy row); '" + cm.Indexed + "' gets " + (pi == null ? "a computed policy" : "'" + pi.Indexed + "'");
            var own = Single(ArgOfType(args, recv, cm, "String", 0), body);
            if (own == null || own.Op != "ldstr") return "the owner of '" + cm.Indexed + "' is not a constant string";
            if (IlParse.ParamTypes(r.Operand).Contains("String"))
            {
                var rargs = CallArgs(c.RFlow, r, out int rrecv);
                var ro = rargs == null ? null : Single(ArgOfType(rargs, rrecv, r, "String", 0), c.R.Body);
                if (ro == null) return "the name argument of '" + r.Indexed + "' cannot be traced";
                if (ro.Text != own.Text) return "the gate's name '" + ro.Indexed + "' becomes the owner '" + own.Indexed + "' (a named gate keeps its name)";
            }
            return null;
        }
        /// <summary>Review finding "GATE does not check the policy constant" (infra.md 4.4: "FaultGate members, with the
        /// same policy constant"): the constants that the removed gate members take as arguments equal, as a multiset, the
        /// ones the added FaultGate members take (a ModuleId argument is not a policy constant). When the stack flow is not
        /// known, every constant of each side counts.</summary>
        static string CheckGatePolicy(Hunk h, ClassContext c)
        {
            // review round 5 (finding "GATE compares policy constants as one sorted multiset per hunk, so two gates' policies
            // can be swapped"): the k-th removed gate member call and the k-th added FaultGate member call (CheckGateMap's
            // order) take the same constants, position by position; without a stack flow, every constant of each side in
            // order
            var gate = Rule("GATE");
            List<List<long>> Constants(bool removed)
            {
                var side = removed ? h.Removed : h.Added; var flow = removed ? c?.RFlow : c?.CFlow; var body = removed ? c?.R?.Body : c?.C?.Body;
                var calls = new List<List<long>>();
                if (flow == null || !flow.Ok || body == null) { calls.Add(side.Select(IlParse.LdcValue).Where(v => v.HasValue).Select(v => v.Value).ToList()); return calls; }
                // M1 B2c: a removed field of an old gate type (Tripped, Name) is a gate member too; it pairs with a FaultGate
                // getter (CheckGateMap's order)
                // M1 B8a: an added set_Sink is no gate member (CheckGateSinks ties it to its constructor; it takes no constant)
                foreach (var x in side.Where(x => (IsCall(x) || (removed && IsFieldOp(x) && c?.Rules != null && c.Rules.Has("gate-type", OwnerType(x)))) &&
                                                  (removed ? gate.OwnsRemoved(x, c) : gate.OwnsAdded(x, c)) && !(!removed && IsSetSink(x))))
                {
                    var list = new List<long>();
                    var ps = IlParse.ParamTypes(x.Operand);
                    var popped = flow.Popped[x.Index];
                    int receiver = Math.Max(0, popped.Count - ps.Count);
                    for (int k = 0; k < popped.Count; k++)
                    {
                        if (k >= receiver && k - receiver < ps.Count && ps[k - receiver] == "TwinCells.Platform.ModuleId") continue;
                        var set = popped[k];
                        if (set.Count != 1 || set.First() < 0) continue;
                        var v = IlParse.LdcValue(body[set.First()]);
                        if (v.HasValue) list.Add(v.Value);
                    }
                    calls.Add(list);
                }
                return calls;
            }
            var r = Constants(true); var a = Constants(false);
            string Show(List<List<long>> l) => string.Join(" ", l.Select(x => "(" + string.Join(",", x) + ")"));
            if (r.Count != a.Count) return "the gate policy constants differ: removed " + Show(r) + ", added " + Show(a);
            for (int i = 0; i < r.Count; i++)
                if (!r[i].SequenceEqual(a[i])) return "the gate policy constants differ (gate member " + (i + 1) + " in order): removed " + Show(r) + ", added " + Show(a);
            return null;
        }
        /// <summary>PINMOVE (D-M1-08): each removed 64-hex literal pairs, in order, with an added pinmove-const member whose
        /// row names the literal's first 8 hex digits (review round 3: any EnvironmentPins member was accepted).</summary>
        static string CheckPinmove(Hunk h, ClassContext c)
        {
            var hex = h.Removed.Where(Hex64Str).ToList();
            var consts = h.Added.Where(x => In(c, "pinmove-const", x)).ToList();
            if (hex.Count != consts.Count) return "removes " + hex.Count + " 64-hex literal(s) and adds " + consts.Count + " EnvironmentPins constant(s)";
            for (int i = 0; i < hex.Count; i++)
            {
                var want = c.Rules.Extra("pinmove-const", MemberKey(consts[i]));
                if (!string.Equals(IlParse.LdstrValue(hex[i]).Substring(0, 8), want, StringComparison.OrdinalIgnoreCase))
                    return "the literal " + IlParse.LdstrValue(hex[i]).Substring(0, 8) + "... becomes " + MemberKey(consts[i]) + ", whose row names " + want;
            }
            return null;
        }
        /// <summary>M1 B3 fixes round 2 (verifier findings "D-M1-08's FileMatches conversion of a part's DCCM-file pin check is
        /// unexplained by G-PARITY" and "PIN accepts deleting a DCCM-file pin check that D-M1-08 says each part must keep"):
        /// a part keeps the check site of a DCCM framework file pin (a pin-file row: the file name and the first 8 hex digits
        /// of its pin; the three of EnvironmentPins.PinnedFiles). In a PIN hunk (alone or in a pair) every removed 64-hex
        /// literal of a pin-file row is either moved (an added pinmove-const member with the same 8 digits: PINMOVE) or the
        /// hunk converts that one check: exactly one added `ldstr "&lt;file&gt;"; call EnvironmentPins.FileMatches` (the
        /// pin-file-added row) whose argument is the constant file of the literal's row and whose result decides the hunk's one
        /// added conditional branch (brtrue/brfalse, nothing else added), with the polarity of the removed comparison (the
        /// literal feeds op_Inequality/op_Equality/Equals, which feeds one brtrue/brfalse: taken when the file matches, or
        /// taken when it does not) and to the same place through the alignment; the check site, its other conditions and its
        /// failure block are the part's (kept or removed as PIN removes pin material; M1 B9 fixes round 1: a removed condition
        /// that jumps out of the removed code must be decided by removed pin material, so the converted check keeps its
        /// IsNullOrEmpty guard, checklist K4). Anything else that removes such a
        /// literal is no plumbing. Not covered (MANUAL rows of the porting batch): a file pin passed to a helper
        /// (OptHost/OptClient/OptMinimap/ChainCache `Loaded(name, pin)`, CallbackFinalization), and a comparison stored in a
        /// local before its branch. The hlboot pin is not a pin-file row: a part's own hlboot check is deleted (PIN), the
        /// start-up gate pins hlboot (migration design 1.7).</summary>
        static string CheckFilePin(Hunk h, ClassContext c)
        {
            if (c?.Rules == null) return null;
            string FileOf(string hex)
            {
                foreach (var kv in c.Rules.All("pin-file"))
                    if (hex != null && hex.StartsWith(kv.Value, StringComparison.OrdinalIgnoreCase)) return kv.Key;
                return null;
            }
            var fileHex = h.Removed.Where(x => Hex64Str(x) && FileOf(IlParse.LdstrValue(x)) != null).ToList();
            var calls = h.Added.Where(x => In(c, "pin-file-added", x)).ToList();
            if (fileHex.Count == 0 && calls.Count == 0) return null;
            // a literal moved to its EnvironmentPins constant (PINMOVE) is no removed check
            var moved = h.Added.Where(x => In(c, "pinmove-const", x)).Select(x => c.Rules.Extra("pinmove-const", MemberKey(x))).ToList();
            var dropped = new List<IlInstr>();
            foreach (var x in fileHex)
            {
                var v = IlParse.LdstrValue(x);
                int k = moved.FindIndex(m => m != null && v.StartsWith(m, StringComparison.OrdinalIgnoreCase));
                if (k >= 0) moved.RemoveAt(k); else dropped.Add(x);
            }
            if (calls.Count == 0)
            {
                if (dropped.Count == 0) return null;
                var f = FileOf(IlParse.LdstrValue(dropped[0]));
                return "removes the DCCM file pin check of " + f + " (" + IlParse.LdstrValue(dropped[0]).Substring(0, 8) + "...; D-M1-08: the part keeps its check site; convert it to EnvironmentPins.FileMatches(\"" + f + "\") or move the literal to its EnvironmentPins constant)";
            }
            if (calls.Count != 1 || dropped.Count != 1)
                return "adds " + calls.Count + " EnvironmentPins.FileMatches call(s) for " + dropped.Count + " removed DCCM file pin literal(s) (one check converts to one call)";
            var call = calls[0];
            var hex = dropped[0];
            string file = FileOf(IlParse.LdstrValue(hex));
            var rf = c.RFlow; var cf = c.CFlow;
            if (rf == null || !rf.Ok || cf == null || !cf.Ok || c.R == null || c.C == null || c.Diff == null)
                return "the DCCM file pin conversion is checked through the stack flow (not followed)";
            // the argument: the constant file name of the literal's row
            var args = call.Index < cf.Popped.Length ? cf.Popped[call.Index] : null;
            var argIx = args != null && args.Count == 1 && args[0].Count == 1 ? args[0].First() : -1;
            var arg = argIx >= 0 && argIx < c.C.Body.Count ? c.C.Body[argIx] : null;
            if (arg == null || !IsLdstr(arg) || !h.Added.Contains(arg) || IlParse.LdstrValue(arg) != file)
                return "EnvironmentPins.FileMatches(" + (arg == null ? "?" : arg.Text) + ") does not name the constant \"" + file + "\", the file of the removed pin " + IlParse.LdstrValue(hex).Substring(0, 8) + "...";
            // the branch the call's result decides: the hunk's one added brtrue/brfalse, or the comparison's own branch kept
            // by the alignment (the same op on both sides); nothing else is added
            bool TestBranch(IlInstr x) => x.Op == "brtrue" || x.Op == "brtrue.s" || x.Op == "brfalse" || x.Op == "brfalse.s";
            var cbIx = call.Index < cf.Consumers.Length && cf.Consumers[call.Index].Count == 1 ? cf.Consumers[call.Index].First() : -1;
            var cb = cbIx >= 0 && cbIx < c.C.Body.Count ? c.C.Body[cbIx] : null;
            if (cb == null || !TestBranch(cb) || cb.Targets == null || cb.Targets.Length != 1)
                return "the result of EnvironmentPins.FileMatches does not decide one brtrue/brfalse directly";
            bool cbAdded = h.Added.Contains(cb);
            var extra = h.Added.Where(x => x != call && x != arg).ToList();
            if (extra.Count != (cbAdded ? 1 : 0) || (cbAdded && extra[0] != cb))
                return "a converted file pin check adds exactly its file name, FileMatches and (unless the comparison's branch is kept) one brtrue/brfalse on its result (adds: " + string.Join("; ", extra.Select(x => x.Text)) + ")";
            // the removed comparison: literal -> op_Inequality / op_Equality / Equals -> one brtrue/brfalse
            var cmpIx = hex.Index < rf.Consumers.Length && rf.Consumers[hex.Index].Count == 1 ? rf.Consumers[hex.Index].First() : -1;
            var cmp = cmpIx >= 0 && cmpIx < c.R.Body.Count ? c.R.Body[cmpIx] : null;
            var cmpName = cmp != null && IsCall(cmp) && h.Removed.Contains(cmp) ? IlParse.MemberName(cmp.Operand) : null;
            if (cmpName != "op_Inequality" && cmpName != "op_Equality" && cmpName != "Equals")
                return "the removed pin " + IlParse.LdstrValue(hex).Substring(0, 8) + "... is not compared by a removed op_Inequality, op_Equality or Equals (no FileMatches form)";
            var rbIx = cmpIx < rf.Consumers.Length && rf.Consumers[cmpIx].Count == 1 ? rf.Consumers[cmpIx].First() : -1;
            var rb = rbIx >= 0 && rbIx < c.R.Body.Count ? c.R.Body[rbIx] : null;
            if (rb == null || !TestBranch(rb) || rb.Targets == null || rb.Targets.Length != 1)
                return "the removed comparison '" + cmp.Indexed + "' does not decide one brtrue/brfalse directly";
            bool rbRemoved = h.Removed.Contains(rb);
            if (rbRemoved != cbAdded || (!rbRemoved && (rbIx >= c.Diff.MapR.Length || c.Diff.MapR[rbIx] != cbIx)))
                return "the removed comparison's branch '" + rb.Indexed + "' and the branch on FileMatches '" + cb.Indexed + "' are not one converted branch (both new, or the same kept one)";
            bool rMatch = (cmpName == "op_Inequality") == rb.Op.StartsWith("brfalse", StringComparison.Ordinal);
            bool cMatch = cb.Op.StartsWith("brtrue", StringComparison.Ordinal);
            if (rMatch != cMatch)
                return "'" + cb.Indexed + "' is taken when the file " + (cMatch ? "matches" : "does not match") + ", '" + rb.Indexed + "' when the pin " + (rMatch ? "matched" : "did not match") + " (the condition is inverted)";
            int n = c.R.Body.Count, m = c.C.Body.Count;
            if (rbRemoved && IlDiff.AnchorR(c.Diff, rb.Targets[0], n, m) != IlDiff.AnchorC(c.Diff, cb.Targets[0], m))
                return "'" + cb.Indexed + "' jumps to another place than the removed '" + rb.Indexed + "'";
            // M1 B9 fixes round 1 (verifier finding "B9b's IlDiff branch unpairing lets PIN/CheckFilePin explain a dropped
            // IsNullOrEmpty guard of a converted 0Harmony check", part 09's ChainCache.cs:133 with its local operand
            // `ldloc V; get_Location; IsNullOrEmpty; brtrue`; checklist K4: the conversion keeps "the same guard (an IsNullOrEmpty
            // disjunct stays)"): the conversion replaces the hash comparison only. Before B9b the LCS kept the dropped guard's
            // brtrue paired with the brtrue on FileMatches (a "branch" hunk, unexplained); since B9b's unpairing it joins this
            // hunk, and PIN's ties took it along (the guard reads the local the removed Sha256 call reads). So every other removed
            // conditional branch that jumps out of the removed code (a guard disjunct to the kept reaction, a guard conjunct past
            // it) must be decided by removed pin material, as the branches of a pin check deleted with the conversion are (part
            // 25's base and hlboot checks); otherwise the hunk drops a condition of the converted check. A branch that jumps
            // inside the removed code belongs to deleted code, which PIN judges as a whole.
            var removedIx = new HashSet<int>(h.Removed.Select(x => x.Index));
            var pinRule = Rule("PIN");
            foreach (var x in h.Removed)
            {
                if (x == rb || !IsCondBranch(x) || x.Targets.All(t => t >= h.RStart && t < h.REnd)) continue;
                var cond = x.Index < rf.Popped.Length ? ArgTree(rf, c.R.Body, new HashSet<int>(rf.Popped[x.Index].SelectMany(s => s))) : null;
                if (cond != null && cond.Any(y => removedIx.Contains(y.Index) && pinRule.RemovedRole(y, c) == Role.Anchor)) continue;
                return "removed '" + x.Indexed + "' jumps out of the removed code and no removed pin decides it: the converted check loses a condition (checklist K4: its IsNullOrEmpty guard stays)";
            }
            return null;
        }
        /// <summary>Breadcrumb marks only (review finding: no argument or local overwrite may ride along): the added side is
        /// breadcrumb-call members, their step names right before the call ("p&lt;part&gt;.&lt;step&gt;...", the part number
        /// of the hunk's part: review round 3), and the try/finally of an exit mark (leave, endfinally, ret; a local that
        /// carries the return value across the finally, and br or nop) in a method that has the Finally region.
        /// Review round 2: a removed `ret` is accepted only as the exit of a breadcrumb try/finally (an added Finally
        /// region exists, and the hunk adds a `leave` to the method exit inside its try for each removed ret); an added `ret`
        /// only as that exit (outside every protected region, the target of a leave). The only local is the return-value
        /// carrier: `stloc L` right before a leave and `ldloc L` right before the exit ret, with L unused by the matched
        /// code.</summary>
        static string CheckBreadcrumb(Hunk h, ClassContext c)
        {
            // M1 B5b: the LastStep tail of a STALL line is its own form
            if (h.Added.Any(x => x.Op == "call" && In(c, "breadcrumb-tail", x))) return CheckCrumbTail(h, c);
            if (h.Added.Any(x => CrumbTailPiece(x, c) && !IsCrumb(x, c) && !(IsLdstr(x) && StepNameOk(c, IlParse.LdstrValue(x))))) return "a breadcrumb-tail piece without its LastStep tail call";
            var C = c?.C;
            bool methodHasCrumb = C != null && C.Body.Any(x => IsCrumb(x, c));
            var finallies = c?.Diff == null ? new List<IlEh>() : c.Diff.Hunks.Where(x => x.Kind == "eh-added" && x.CEh != null && x.CEh.Kind == "Finally").Select(x => x.CEh).ToList();
            var structure = h.Added.Where(x => CrumbStructureRx.IsMatch(x.Text)).ToList();
            if (structure.Count > 0 && finallies.Count == 0) return "a local, branch or nop added outside the breadcrumb try/finally";
            foreach (var x in structure.Where(x => x.Local >= 0))
            {
                bool store = x.Op.StartsWith("stloc", StringComparison.Ordinal);
                var next = x.Index + 1 < C.Body.Count ? C.Body[x.Index + 1] : null;
                if (store ? next == null || !next.Op.StartsWith("leave", StringComparison.Ordinal) : next == null || next.Op != "ret" || !IsExit(C, x.Index))
                    return "'" + x.Indexed + "' is not the return-value carrier (stloc right before the leave, ldloc right before the exit ret)";
                for (int j = 0; j < C.Body.Count; j++)
                    if (C.Body[j].Local == x.Local && j < c.Diff.MapC.Length && c.Diff.MapC[j] >= 0 && !CarrierOfR(c, x.Local)) return "the carrier local V" + x.Local + " is also used by the matched code";
                if (store && !C.Body.Any(y => y.Local == x.Local && y.Op.StartsWith("ldloc", StringComparison.Ordinal) && y.Index + 1 < C.Body.Count && C.Body[y.Index + 1].Op == "ret"))
                    return "the carrier local V" + x.Local + " is never returned";
            }
            foreach (var s in h.Added.Where(x => x.Op == "ldstr"))
            {
                var next = C != null && s.Index + 1 < C.Body.Count ? C.Body[s.Index + 1] : null;
                if (next == null || !IsCrumb(next, c)) return "the step name " + s.Operand + " is not the argument of the breadcrumb call after it";
            }
            int removedRets = h.Removed.Count(x => x.Op == "ret");
            if (removedRets > 0)
            {
                if (finallies.Count == 0) return "removes a ret outside the try/finally exit conversion";
                var exits = h.Added.Where(x => x.Op.StartsWith("leave", StringComparison.Ordinal) && x.Targets != null && x.Targets.All(t => IsExit(C, t)) &&
                                               finallies.Any(e => x.Index >= e.TryStart && x.Index < e.TryEnd)).ToList();
                if (exits.Count < removedRets) return "removes " + removedRets + " ret but adds " + exits.Count + " leave to the method exit inside the breadcrumb try";
                // review round 4 (finding N-BC-1): a hunk that replaces a removed ret jumps only to the method exit (no leave
                // or br into the following code next to the exit leave)
                foreach (var x in h.Added.Where(x => x.Targets != null))
                    if (!x.Targets.All(t => IsExit(C, t))) return "'" + x.Indexed + "' in a hunk that replaces a removed ret does not jump to the method exit";
            }
            foreach (var r in h.Added.Where(x => x.Op == "ret"))
            {
                if (finallies.Count == 0) return "adds a ret outside the try/finally exit conversion";
                if (!IsExit(C, r.Index)) return "adds a ret inside a protected region";
                if (!C.Body.Any(y => y.Op.StartsWith("leave", StringComparison.Ordinal) && y.Targets != null && y.Targets.Any(t => t == r.Index || (t == r.Index - 1 && IsExit(C, t)))))
                    return "adds a ret that no leave of the try/finally exits to";
            }
            if (h.Added.Any(x => IsCrumb(x, c))) return null;
            return methodHasCrumb ? null : "no breadcrumb call (and not the try/finally structure of a method that has one)";
        }
        /// <summary>M1 B5b (D-M1-12): an added constant string of a proxyv-core row ("core").</summary>
        static bool ProxyCore(IlInstr x, ClassContext c) => IsLdstr(x) && c?.Rules != null && c.Rules.Has("proxyv-core", IlParse.LdstrValue(x));
        /// <summary>M1 B5b (D-M1-12): a load of a local of R that is written only as the out argument of a verifier call (every
        /// other use of the local is an `ldloca` that a proxyv-type member call takes): the verdict the verifier returned
        /// through its out parameter (SRC CoopDiagHooks.cs:56 `Validate(.., out var raw); ProxyRaw = raw;`).</summary>
        static bool ProxyOutLoad(IlInstr x, ClassContext c)
        {
            var R = c?.R; var flow = c?.RFlow;
            if (R == null || flow == null || !flow.Ok || x.Local < 0 || !x.Op.StartsWith("ldloc", StringComparison.Ordinal) || x.Op.StartsWith("ldloca", StringComparison.Ordinal)) return false;
            if (x.Index >= R.Body.Count || !ReferenceEquals(R.Body[x.Index], x) && R.Body[x.Index].Text != x.Text) return false;
            bool any = false;
            foreach (var y in R.Body.Where(y => y.Local == x.Local && y.Index != x.Index))
            {
                if (y.Op.StartsWith("ldloc", StringComparison.Ordinal) && !y.Op.StartsWith("ldloca", StringComparison.Ordinal)) continue;
                if (!y.Op.StartsWith("ldloca", StringComparison.Ordinal)) return false;
                var cons = flow.Consumers[y.Index];
                if (cons.Count != 1 || !(IsMemberOp(R.Body[cons.First()]) && IsCallLike(R.Body[cons.First()]) && c.Rules.TypeListed("proxyv-type", OwnerType(R.Body[cons.First()])))) return false;
                any = true;
            }
            return any;
        }
        /// <summary>M1 B5b (D-M1-12: "each field that printed a GameProxy verifier verdict prints the constant core"; CoopDiag
        /// `proxy raw=core symbolic=core`). In a PROXYV hunk, every added proxyv-core constant has one consumer, which is
        /// matched, and in R that consumer took (at the same argument position) a value this hunk removes: the result of a
        /// removed verifier call or a load of its out local (ProxyOutLoad); and every removed out-local load is replaced so.
        /// The verdict's sink (the property, the line) is matched code, so only the verdict becomes the constant.</summary>
        static string CheckProxyCore(Hunk h, ClassContext c)
        {
            var cores = h.Added.Where(x => ProxyCore(x, c)).ToList();
            var outs = h.Removed.Where(x => ProxyOutLoad(x, c)).ToList();
            if (cores.Count == 0 && outs.Count == 0) return null;
            var cf = c?.CFlow; var rf = c?.RFlow; var d = c?.Diff;
            if (cf == null || !cf.Ok || rf == null || !rf.Ok || d == null) return "D-M1-12: the stack flow is not followed";
            var replaced = new HashSet<int>();
            foreach (var x in cores)
            {
                var cons = cf.Consumers[x.Index].ToList();
                if (cons.Count != 1 || cons[0] < 0 || cons[0] >= d.MapC.Length || d.MapC[cons[0]] < 0) return "D-M1-12: '" + x.Indexed + "' does not go to one matched consumer";
                int q = cons[0], pos = cf.Popped[q].FindIndex(s => s.Contains(x.Index)), rq = d.MapC[q];
                if (pos < 0 || rq >= rf.Popped.Length || pos >= rf.Popped[rq].Count || rf.Popped[rq][pos].Count != 1) return "D-M1-12: the consumer of '" + x.Indexed + "' took no single value in R";
                int p = rf.Popped[rq][pos].First();
                var pr = p >= 0 && p < c.R.Body.Count ? c.R.Body[p] : null;
                if (pr == null || !h.Removed.Contains(pr)) return "D-M1-12: '" + x.Indexed + "' does not take the place of a value this hunk removes";
                bool verdict = ProxyOutLoad(pr, c) || (IsCallLike(pr) && IsMemberOp(pr) && c.Rules.TypeListed("proxyv-type", OwnerType(pr)) && !pr.Operand.Contains("|Void("));
                if (!verdict) return "D-M1-12: '" + x.Indexed + "' replaces '" + pr.Indexed + "', which is no verifier result";
                replaced.Add(p);
            }
            foreach (var o in outs)
                if (!replaced.Contains(o.Index)) return "D-M1-12: the removed verdict load '" + o.Indexed + "' is not replaced by a proxyv-core constant";
            // the out local's write (the verifier call's ldloca) goes with the verifier: no matched code may still read it
            foreach (var a in h.Removed.Where(x => x.Local >= 0 && x.Op.StartsWith("ldloca", StringComparison.Ordinal)))
                for (int i = 0; i < c.R.Body.Count; i++)
                    if (i < d.MapR.Length && d.MapR[i] >= 0 && c.R.Body[i].Local == a.Local)
                        return "D-M1-12: the verifier's out local of '" + a.Indexed + "' is still read by '" + c.R.Body[i].Indexed + "' (its verdict must become the constant)";
            return null;
        }
        const string ConcatOf3 = "System.String::Concat|String(String,String,String)";
        /// <summary>M1 B5b: an instruction of the LastStep tail form (CheckCrumbTail): the tail call of a breadcrumb-tail row,
        /// the " " separator, or String.Concat(String, String, String).</summary>
        static bool CrumbTailPiece(IlInstr x, ClassContext c) =>
            (x.Op == "call" && In(c, "breadcrumb-tail", x)) || (IsLdstr(x) && IlParse.LdstrValue(x) == " ") || (x.Op == "call" && x.Operand == ConcatOf3);
        /// <summary>M1 B5b (migration design 2.2 row 3, port review 9.5): CoopDiag's STALL and "STALL ended" lines append the
        /// LastStep tail: `Log(&lt;line&gt;)` becomes `Log(string.Concat(&lt;line&gt;, " ", LastStep.Tail()))`. The hunk removes
        /// nothing and adds exactly `ldstr " "; call &lt;tail&gt;(); call String::Concat(String,String,String)`, where the tail
        /// is the parameterless String member of a breadcrumb-tail row whose extra column is the hunk's part. Concat's first
        /// argument is one matched instruction (the unchanged line value) and its one consumer is matched too; in R that
        /// consumer took exactly the image of that value at the same argument position: the tail is spliced into the one line
        /// and nothing else changes (the line's text, its sink and every other argument are matched code).</summary>
        static string CheckCrumbTail(Hunk h, ClassContext c)
        {
            if (h.Removed.Count > 0) return "a breadcrumb tail removes nothing";
            var a = h.Added;
            if (a.Count != 3 || !IsLdstr(a[0]) || IlParse.LdstrValue(a[0]) != " " || a[1].Op != "call" || !In(c, "breadcrumb-tail", a[1]) ||
                !a[1].Operand.EndsWith("|String()", StringComparison.Ordinal) || a[2].Op != "call" || a[2].Operand != ConcatOf3)
                return "not exactly `ldstr \" \"; call <breadcrumb-tail>(); call " + ConcatOf3 + "`";
            var part = c.Rules.Extra("breadcrumb-tail", MemberKey(a[1]));
            if (c.ModuleIdValue <= 0 || part != c.ModuleIdValue.ToString("00", CultureInfo.InvariantCulture))
                return "the breadcrumb-tail row of " + MemberKey(a[1]) + " is for part " + part + ", not this part";
            var cf = c.CFlow; var rf = c.RFlow; var d = c.Diff;
            if (cf == null || !cf.Ok || rf == null || !rf.Ok || d == null) return "the stack flow is not followed";
            int k = a[2].Index;
            var args = cf.Popped[k];
            if (args.Count != 3 || args[1].Count != 1 || args[1].First() != a[0].Index || args[2].Count != 1 || args[2].First() != a[1].Index)
                return "Concat's second and third arguments are not the separator and the tail";
            if (args[0].Count != 1) return "the line value of the tail has more than one producer";
            int p0 = args[0].First();
            if (p0 < 0 || p0 >= d.MapC.Length || d.MapC[p0] < 0) return "the line value of the tail is not a matched instruction";
            var cons = cf.Consumers[k].ToList();
            if (cons.Count != 1 || cons[0] < 0 || cons[0] >= d.MapC.Length || d.MapC[cons[0]] < 0) return "the tailed line does not go to one matched consumer";
            int q = cons[0];
            int pos = cf.Popped[q].FindIndex(s => s.Contains(k));
            int rq = d.MapC[q], rp0 = d.MapC[p0];
            if (pos < 0 || rq >= rf.Popped.Length || pos >= rf.Popped[rq].Count || rf.Popped[rq][pos].Count != 1 || rf.Popped[rq][pos].First() != rp0)
                return "in R the line's consumer did not take the same line value at that argument (the tail is not spliced into one line)";
            return null;
        }
        /// <summary>M1 B5a (false reject found by DeadCameraPatch.SelectTarget, the first ported breadcrumb in a method that
        /// already returns from inside a try): the compiler gives a method one return-value local, so when R already had
        /// one (its returns inside a try/catch are `stloc L; leave` to the exit), the breadcrumb try/finally reuses it and
        /// the matched returns use the carrier too. Accepted only when the C carrier is the image (R->C local mapping) of an
        /// R local that is itself a return-value carrier: every R use of it is `stloc` right before a `leave` to the method
        /// exit, or the `ldloc` right before the exit `ret`.</summary>
        static bool CarrierOfR(ClassContext c, int cLocal)
        {
            var d = c?.Diff; var R = c?.R;
            if (d == null || R == null || !d.LocalC2R.TryGetValue(cLocal, out int rl)) return false;
            bool any = false;
            for (int i = 0; i < R.Body.Count; i++)
            {
                var x = R.Body[i];
                if (x.Local != rl) continue;
                any = true;
                var next = i + 1 < R.Body.Count ? R.Body[i + 1] : null;
                if (x.Op.StartsWith("stloc", StringComparison.Ordinal))
                {
                    if (next == null || !next.Op.StartsWith("leave", StringComparison.Ordinal) || next.Targets == null || !next.Targets.All(t => IsExit(R, t))) return false;
                }
                else if (x.Op.StartsWith("ldloc", StringComparison.Ordinal) && !x.Op.StartsWith("ldloca", StringComparison.Ordinal))
                {
                    if (next == null || next.Op != "ret" || !IsExit(R, i)) return false;
                }
                else return false;
            }
            return any;
        }
        /// <summary>Instruction t is the method exit: a `ret` (or the `ldloc` of the return value right before it) outside
        /// every protected region and handler.</summary>
        static bool IsExit(IlMethod C, int t)
        {
            if (C == null || t < 0 || t >= C.Body.Count) return false;
            var x = C.Body[t];
            bool exit = x.Op == "ret" || (x.Op.StartsWith("ldloc", StringComparison.Ordinal) && !x.Op.StartsWith("ldloca", StringComparison.Ordinal) && t + 1 < C.Body.Count && C.Body[t + 1].Op == "ret");
            return exit && !C.Eh.Any(e => (t >= e.TryStart && t < e.TryEnd) || (t >= e.HStart && t < e.HEnd));
        }
        /// <summary>M1 B9a (gate false reject first met in parts 16 and 17: counted methods whose parameters a lambda captures):
        /// the C instructions before the counter are exactly the compiler's closure prologue, which the C# compiler emits before
        /// the method's first statement, where the parts pass puts the counter: `newobj &lt;Type&gt;/&lt;&gt;c__DisplayClass...::.ctor|Void()`
        /// of a display class nested directly in the method's own type, `stloc` of it, then for each captured parameter `ldloc` of
        /// that local, `ldarg` (each parameter once) and `stfld` of a field of that display class; or, when the compiler keeps the
        /// display class on the stack (used once), `newobj` and for each captured parameter `dup`, `ldarg`, `stfld`. Those
        /// instructions are outside the hunk, so R has the same prologue. Anything else before the counter stays "not at method
        /// entry" (fail closed).</summary>
        static bool ClosurePrologue(IlMethod C, int end)
        {
            if (C == null || end < 1 || end > C.Body.Count) return false;
            var b = C.Body;
            // M1 B10a (gate false reject first met in part 19, CoopSyncFixes.ReadConnectionId: a local function that captures a
            // parameter): the compiler keeps that display class as a struct in a local, so there is no newobj; for each captured
            // parameter `ldloca` of that one local, `ldarg` (each parameter once), `stfld` of a field of one display struct nested
            // directly in the method's own type. Anything else stays "not at method entry" (fail closed).
            if (b[0].Op.StartsWith("ldloca", StringComparison.Ordinal)) return StructClosurePrologue(C, end);
            const string ctorTail = "::.ctor|Void()";
            if (b[0].Op != "newobj" || !b[0].Operand.EndsWith(ctorTail, StringComparison.Ordinal)) return false;
            var dc = b[0].Operand.Substring(0, b[0].Operand.Length - ctorTail.Length);
            var prefix = C.Type + "/<>c__DisplayClass";
            if (C.Type.Length == 0 || !dc.StartsWith(prefix, StringComparison.Ordinal) || dc.IndexOf('/', prefix.Length) >= 0) return false;
            // two shapes: the display class in a local (stloc; then ldloc, ldarg, stfld per parameter) or, used once, on the stack
            // (dup, ldarg, stfld per parameter; the object stays on the stack across the first statement)
            bool inLocal = end > 1 && b[1].Op.StartsWith("stloc", StringComparison.Ordinal);
            if (inLocal && b[1].Local < 0) return false;
            int local = b[1].Local;
            var seen = new HashSet<int>();
            for (int i = inLocal ? 2 : 1; i < end; i += 3)
            {
                if (i + 3 > end) return false;
                IlInstr l = b[i], a = b[i + 1], s = b[i + 2];
                if (inLocal ? !l.Op.StartsWith("ldloc", StringComparison.Ordinal) || l.Op.StartsWith("ldloca", StringComparison.Ordinal) || l.Local != local : l.Op != "dup") return false;
                if (!a.Op.StartsWith("ldarg", StringComparison.Ordinal) || a.Op.StartsWith("ldarga", StringComparison.Ordinal)) return false;
                int arg = ArgIndex(a);
                if (arg < 0 || !seen.Add(arg)) return false;
                if (s.Op != "stfld" || !s.Operand.StartsWith(dc + "::", StringComparison.Ordinal)) return false;
            }
            return true;
        }
        /// <summary>M1 B10a: the struct form of ClosurePrologue (see there): `(ldloca L; ldarg n; stfld DC::f)+` over one local L,
        /// each parameter once, every field of one display struct DC = &lt;Type&gt;/&lt;&gt;c__DisplayClass... nested directly in the
        /// method's own type.</summary>
        static bool StructClosurePrologue(IlMethod C, int end)
        {
            var b = C.Body;
            int local = b[0].Local;
            if (local < 0 || C.Type.Length == 0 || end % 3 != 0) return false;
            var prefix = C.Type + "/<>c__DisplayClass";
            string dc = null;
            var seen = new HashSet<int>();
            for (int i = 0; i < end; i += 3)
            {
                IlInstr l = b[i], a = b[i + 1], s = b[i + 2];
                if (!l.Op.StartsWith("ldloca", StringComparison.Ordinal) || l.Local != local) return false;
                if (!a.Op.StartsWith("ldarg", StringComparison.Ordinal) || a.Op.StartsWith("ldarga", StringComparison.Ordinal)) return false;
                int arg = ArgIndex(a);
                if (arg < 0 || !seen.Add(arg)) return false;
                int sep = s.Op == "stfld" ? s.Operand.IndexOf("::", StringComparison.Ordinal) : -1;
                if (sep < 0) return false;
                var owner = s.Operand.Substring(0, sep);
                if (!owner.StartsWith(prefix, StringComparison.Ordinal) || owner.IndexOf('/', prefix.Length) >= 0) return false;
                if (dc == null) dc = owner; else if (owner != dc) return false;
            }
            return true;
        }
        static string CheckCounter(Hunk h, ClassContext c)
        {
            if (h.Removed.Count > 0) return "removes instructions";
            var a = h.Added;
            if (a.Count == 1 && IlParse.LdcValue(a[0]) == 0)
            {
                var next = c?.C != null && h.CEnd < c.C.Body.Count ? c.C.Body[h.CEnd] : null;
                if (next != null && (next.Op == "call" || next.Op == "callvirt" || next.Op == "newobj") && c.MultiTargetKeys.Contains(next.Operand)) return null;
                return "an added zero that is not the direct sub-slot argument of a multi-target method";
            }
            // M1 B9a: or right after the compiler's closure prologue (ClosurePrologue), which comes before the first statement
            if (h.CStart != 0 && !ClosurePrologue(c?.C, h.CStart)) return "not at method entry";
            // review round 4 (finding "a hand-written PatchCounters.Hit"): only a counted method of build/patch-methods.tsv
            // carries a counter
            var key = c?.C == null ? null : c.C.Type + "::" + c.C.Name;
            if (key == null || c.CountedKeys == null || !c.CountedKeys.Contains(key)) return "a counter at the entry of " + (key ?? "?") + ", which has no build/patch-methods.tsv row";
            // M1 B3a (gap G-B3-3): the counted method with its signature (an overload of a counted name is another method)
            if (c.CountedMethods != null && !c.CountedMethods.Contains(c.C.Key))
                return "a counter at the entry of " + c.C.Key + ", which is not the one counted method " + key + " of build/patch-methods.tsv (the name is overloaded, or this is another overload)";
            bool one = a.Count == 2 && IlParse.LdcValue(a[0]).HasValue && a[1].Text == "call TwinCells.Platform.PatchCounters::Hit|Void(Int32)";
            bool two = a.Count == 3 && IlParse.LdcValue(a[0]).HasValue && a[1].Op.StartsWith("ldarg", StringComparison.Ordinal) &&
                       a[2].Text == "call TwinCells.Platform.PatchCounters::Hit|Void(Int32,Int32)";
            if (two && !c.MultiTargetKeys.Contains(c.C.Key))
                return "Hit(slot, sub) outside the shared body of a multi-target method";
            // The second argument must be the trailing sub-slot parameter.
            if (two && c?.C != null)
            {
                int n = IlParse.ParamCount("M::M|" + c.C.Sig);
                bool instance = !string.IsNullOrEmpty(c.C.Meta) && c.C.Meta.Contains("flags=") && !Regex.IsMatch(c.C.Meta, @"(^|;)flags=[^;]*\bStatic\b");
                int want = n - 1 + (instance ? 1 : 0);
                if (ArgIndex(a[1]) != want) return "Hit(slot, " + a[1].Text + ") does not pass the trailing counter sub-slot (argument " + want + ")";
            }
            return one || two ? null : "not 'ldc <slot>; [ldarg __tcCounterSub]; call PatchCounters::Hit' at method entry";
        }
        static string CheckReport(Hunk h, ClassContext c)
        {
            if (h.Removed.Count > 0) return "removes instructions";
            if (h.Added.Count < 3) return "too short for Matched(slot, n)";
            // M1 B7a (gap G3-P-4): or Matched(first slot, n, __originalMethod) of a transpiler with a row per target
            bool three = h.Added[h.Added.Count - 1].Text == IlParse.MatchedCall3;
            if (h.Added[h.Added.Count - 1].Text != IlParse.MatchedCall && !three) return "does not end with HookHub::Matched(Int32,Int32) or HookHub::Matched(Int32,Int32,MethodBase)";
            if (!IlParse.LdcValue(h.Added[0]).HasValue) return "does not start with the slot constant";
            if (h.Added.Count(x => IlParse.IsMatchedCall(x.Text)) != 1) return "more than one Matched call";
            // review finding: every added instruction is part of Matched's two argument expressions (slot first), so no
            // store, no popped getter and no other call rides along
            var matched = h.Added[h.Added.Count - 1];
            var flow = c?.CFlow;
            if (flow == null || !flow.Ok || flow.Popped[matched.Index].Count != (three ? 3 : 2)) return "the arguments of Matched cannot be traced";
            var inHunk = new HashSet<int>(h.Added.Select(x => x.Index));
            var tree = new HashSet<int> { matched.Index };
            var todo = new Stack<int>(); todo.Push(matched.Index);
            while (todo.Count > 0)
            {
                int i = todo.Pop();
                foreach (var set in flow.Popped[i]) foreach (var p in set) if (p >= 0 && inHunk.Contains(p) && tree.Add(p)) todo.Push(p);
            }
            var stray = h.Added.FirstOrDefault(x => !tree.Contains(x.Index));
            if (stray != null) return "'" + stray.Indexed + "' is not part of Matched's arguments";
            var slot = flow.Popped[matched.Index][0];
            if (slot.Count != 1 || slot.First() != h.Added[0].Index) return "the slot constant is not Matched's first argument";
            // review round 4 (finding N-REPORT-1): the count is a computed value. M1 B3a (gap G-B3-2; findings R5-REPORT-1/2,
            // R6/R7 q3 and q4): it is exactly the count the transpiler's own matching produced, in one of these forms: a local
            // (`replaced`, `sites`), the Length of a local array (`found.Length`) or a listed count getter of a local; in an
            // iterator transpiler the same on a hoisted local of its state machine (`ldarg.0; ldfld <replaced>5__2`). No
            // arithmetic (`n - n + 1`, `found.Length - found.Length + 1`), no conditional (`found.Length > 0 ? 1 : 0`), no
            // static or other field (a `static readonly` expected count), no constant; and the local (or hoisted field) is
            // written somewhere in the method with a value that is not a constant (a flag set to 1 is no count).
            var count = ArgTree(flow, c.C.Body, flow.Popped[matched.Index][1]);
            if (count == null) return "the count of Matched cannot be traced";
            var form = ReportCountForm(count, c);
            if (form != null) return "the count of Matched " + form;
            // and Matched is reported only by a reported transpiler of build/transpilers.tsv (an iterator's MoveNext reports
            // for the transpiler method that declares it)
            var key = ReportOwnerKey(c.C);
            if (c.ReportedTranspilers == null || !c.ReportedTranspilers.Contains(key)) return "Matched in " + key + ", which is no reported transpiler of build/transpilers.tsv";
            // M1 B7a (gap G3-P-4): the target travels with the report exactly when the transpiler has a row per target; the
            // third argument is the transpiler's own trailing MethodBase parameter (__originalMethod), loaded as it is
            bool multi = c.ReportedMultiTranspilers != null && c.ReportedMultiTranspilers.Contains(key);
            if (three != multi)
                return three ? "Matched(slot, n, original) in " + key + ", which has one build/transpilers.tsv row"
                             : "Matched(slot, n) in " + key + ", which has a build/transpilers.tsv row per target (its report must carry __originalMethod)";
            if (three)
            {
                var orig = flow.Popped[matched.Index][2];
                var o = orig.Count == 1 && orig.First() >= 0 && orig.First() < c.C.Body.Count ? c.C.Body[orig.First()] : null;
                var ps = IlParse.ParamTypes("M::M|" + c.C.Sig);
                bool instance = !string.IsNullOrEmpty(c.C.Meta) && c.C.Meta.Contains("flags=") && !Regex.IsMatch(c.C.Meta, @"(^|;)flags=[^;]*\bStatic\b");
                int want = ps.Count - 1 + (instance ? 1 : 0);
                if (o == null || !o.Op.StartsWith("ldarg", StringComparison.Ordinal) || o.Op.StartsWith("ldarga", StringComparison.Ordinal) || ArgIndex(o) != want ||
                    ps.Count == 0 || ps[ps.Count - 1] != "System.Reflection.MethodBase")
                    return "the third argument of Matched is not the transpiler's trailing MethodBase parameter (__originalMethod, argument " + want + ")";
            }
            return null;
        }

        static readonly Regex StateMachineType = new Regex(@"^(?<outer>.+)/<(?<name>[^<>]+)>d__#$", RegexOptions.CultureInvariant);
        /// <summary>M1 B3a: "Type::Method" of the transpiler a method reports for: the method itself, or for the MoveNext of an
        /// iterator state machine ("Outer/&lt;Name&gt;d__#") the iterator method Outer::Name.</summary>
        public static string ReportOwnerKey(IlMethod m)
        {
            if (m.Name == "MoveNext")
            {
                var sm = StateMachineType.Match(m.Type);
                if (sm.Success) return sm.Groups["outer"].Value + "::" + sm.Groups["name"].Value;
            }
            return m.Type + "::" + m.Name;
        }
        /// <summary>M1 B3a (gap G-B3-2): null when the count expression (the instructions feeding Matched's second argument,
        /// body order) is one of the accepted forms and its local or hoisted field is written with a computed value in the
        /// method; else why not. M1 B3 fixes round 2 (verifier finding "REPORT accepts a count that is not the matching's
        /// count"; documented limit, not tightened): the form is syntactic. Any local (or hoisted field) the method writes
        /// with a non-constant value, or a listed Count/Length getter of one, is accepted, so an index local
        /// (`HookHub.Matched(2, p)` with `int p = found[0]`) or the whole instruction list (`HookHub.Matched(6, code.Count)`)
        /// passes; at run time such a count rarely equals the transpilers.tsv expectation, and a MISMATCH fails the module at
        /// its install (fail closed); every parts batch's diff review rejects it (offline verification K5).</summary>
        static string ReportCountForm(List<IlInstr> count, ClassContext c)
        {
            static bool LdLoc(IlInstr x) => x.Local >= 0 && x.Op.StartsWith("ldloc", StringComparison.Ordinal) && !x.Op.StartsWith("ldloca", StringComparison.Ordinal);
            bool Getter(IlInstr x) => (x.Op == "call" || x.Op == "callvirt") && In(c, "report-count", x) && IlParse.ParamTypes(x.Operand).Count == 0;
            bool StateField(IlInstr x) => x.Op == "ldfld" && c.C != null && c.C.Name == "MoveNext" && StateMachineType.IsMatch(c.C.Type) && OwnerType(x) == c.C.Type;
            var body = c.C.Body; var flow = c.CFlow;
            // the source of the count: a local (index) or a state-machine field (operand), then what may follow it
            IlInstr src; int rest;
            if (count.Count >= 1 && LdLoc(count[0])) { src = count[0]; rest = 1; }
            else if (count.Count >= 2 && count[0].Op == "ldarg.0" && StateField(count[1])) { src = count[1]; rest = 2; }
            else return "is not a local of the matching (or a hoisted local of its iterator): " + string.Join("; ", count.Select(x => x.Indexed));
            var tail = count.Skip(rest).ToList();
            bool ok = tail.Count == 0 ? (src.Local >= 0 || FieldType(src) == "Int32")
                    : tail.Count == 2 && tail[0].Op == "ldlen" && tail[1].Op == "conv.i4"
                    || tail.Count == 1 && Getter(tail[0]);
            if (!ok) return "is not the local itself, its array Length or a report-count getter of it (no arithmetic, conditional or other code): " + string.Join("; ", count.Select(x => x.Indexed));
            // written by the matching: at least one store of a value that is not a constant
            bool computed = false;
            for (int i = 0; i < body.Count && !computed; i++)
            {
                var x = body[i];
                bool store = src.Local >= 0 ? x.Local == src.Local && x.Op.StartsWith("stloc", StringComparison.Ordinal) : x.Op == "stfld" && x.Operand == src.Operand;
                if (!store || flow == null || !flow.Ok || i >= flow.Popped.Length || flow.Popped[i].Count == 0) continue;
                var value = flow.Popped[i][flow.Popped[i].Count - 1];
                computed = value.Any(p => p < 0 || !(IsLdc(body[p]) || body[p].Op == "ldnull" || body[p].Op == "ldstr"));
            }
            return computed ? null : "reads " + src.Indexed + ", which the method only ever sets to constants (a flag, not the count of its matches)";
        }
        /// <summary>HELPER (D-M1-23 b, migration design section 3). Review round 4 (finding "arguments of converted calls ride
        /// along", HELPER part): the hunk lies in the arguments of one helper call pair (the R call and the C call of a
        /// parity-sigmap.tsv HELPER row: in the hunk, or the aligned call the hunk's values flow into), and every argument
        /// of that pair is compared position by position: the Harmony instance may become the ModuleId (ModuleIdArguments
        /// checks its value), a Type argument names the same type (a run-time Type field through its type binding row), a
        /// String keeps its constant and nullness, any other argument is the same expression. A reshaped signature (another
        /// parameter count) and a dictionary lookup of a pin-table key have no positional form (a MANUAL row, or the B5
        /// mapping).</summary>
        static string CheckHelper(Hunk h, ClassContext c)
        {
            var helper = c?.HelperKeys ?? new HashSet<string>(StringComparer.Ordinal);
            bool pinForm = c != null && c.HelperPairs.Count > 0;
            foreach (var x in h.Removed.Concat(h.Added))
            {
                if (x.Op != "call" && x.Op != "callvirt") continue;
                if (IsTypeofCall(x)) continue;
                // M1 B5b (gap G-B5-2): in the pin-table form the inserted target argument is a HookHub target designator
                // (HelperArguments checks that each one is that argument and names the key's target)
                if (pinForm && h.Added.Contains(x) && Hub(c, x) == "target") continue;
                // and a by-reference parameter type of that designator (PinTargetArgument: inside its Type[] only)
                if (pinForm && h.Added.Contains(x) && IsMakeByRefCall(x)) continue;
                if (!helper.Contains(x.Operand)) return "calls " + x.Operand + ", which is no helper of parity-sigmap.tsv";
            }
            if (c?.C == null || c.R == null || c.Diff == null) return "no alignment";
            IlInstr cCall = h.Added.FirstOrDefault(x => IsCall(x) && helper.Contains(x.Operand)) ?? ConsumingCall(c.CFlow, c.C.Body, h.Added, x => helper.Contains(x.Operand));
            IlInstr rCall = h.Removed.FirstOrDefault(x => IsCall(x) && helper.Contains(x.Operand)) ?? ConsumingCall(c.RFlow, c.R.Body, h.Removed, x => helper.Contains(x.Operand));
            // M1 B5b (gap G-B5-2): a pin-table helper row changes the arity, so its R call (R key) and C call (C key) are not
            // aligned; the pair is the R call of that row that the hunk holding the C call removes (one, in the same hunk)
            // the typed target's argument array (newarr, dup, the stelem.ref of each element) has no consumer chain to the
            // helper call (a stelem.ref pushes nothing): its helper call is the one whose argument tree with array elements
            // (CallTreeWithArrays) holds every added instruction of the hunk
            if (cCall == null && rCall == null && pinForm && h.Removed.Count == 0 && c.CFlow != null && c.CFlow.Ok)
            {
                var cands = c.C.Body.Where(x => IsCall(x) && c.HelperPairs.ContainsValue(x.Operand)).Where(x =>
                { var t = CallTreeWithArrays(c.CFlow, c.C.Body, x); return t != null && h.Added.All(a => t.Contains(a.Index)); }).ToList();
                if (cands.Count == 1) cCall = cands[0];
            }
            if (cCall == null && rCall == null) return "not at a helper call site";
            if (rCall == null && c.Diff.MapC[cCall.Index] >= 0) rCall = c.R.Body[c.Diff.MapC[cCall.Index]];
            if (cCall == null && c.Diff.MapR[rCall.Index] >= 0) cCall = c.C.Body[c.Diff.MapR[rCall.Index]];
            if (rCall == null && cCall != null && pinForm)
            {
                var hc = c.Diff.Hunks.FirstOrDefault(x => x.Kind == "body" && x.Added.Contains(cCall));
                var cands = hc == null ? new List<IlInstr>() : hc.Removed.Where(x => IsCall(x) && c.HelperPairs.TryGetValue(x.Operand, out var to) && to == cCall.Operand).ToList();
                if (cands.Count == 1) rCall = cands[0];
            }
            if (cCall == null && rCall != null && pinForm && c.HelperPairs.TryGetValue(rCall.Operand, out var cKey))
            {
                var hr = c.Diff.Hunks.FirstOrDefault(x => x.Kind == "body" && x.Removed.Contains(rCall));
                var cands = hr == null ? new List<IlInstr>() : hr.Added.Where(x => IsCall(x) && x.Operand == cKey).ToList();
                if (cands.Count == 1) cCall = cands[0];
            }
            if (rCall != null && cCall != null && pinForm && c.HelperPairs.TryGetValue(rCall.Operand, out var pairKey) && pairKey == cCall.Operand)
            {
                var hc = c.Diff.Hunks.FirstOrDefault(x => x.Kind == "body" && x.Added.Contains(cCall));
                if (hc == null || !hc.Removed.Contains(rCall)) return "the R and C helper calls of the pin-table site are not removed and added by one hunk";
                var rTree0 = CallTree(c.RFlow, c.R.Body, rCall); var cTree0 = CallTreeWithArrays(c.CFlow, c.C.Body, cCall);
                if (rTree0 == null || cTree0 == null) return "the helper call arguments cannot be traced";
                var stray0 = h.Removed.FirstOrDefault(x => x != rCall && !rTree0.Contains(x.Index)) ?? h.Added.FirstOrDefault(x => x != cCall && !cTree0.Contains(x.Index));
                if (stray0 != null) return "'" + stray0.Indexed + "' is not an argument of the helper call";
                return HelperArguments(rCall, cCall, c, h);
            }
            if (rCall == null || cCall == null || !helper.Contains(rCall.Operand) || !helper.Contains(cCall.Operand)) return "the helper call pair of the site is not found";
            bool pairInHunk = h.Removed.Contains(rCall) && h.Added.Contains(cCall);
            if (!pairInHunk && !(rCall.Index < c.Diff.MapR.Length && c.Diff.MapR[rCall.Index] == cCall.Index)) return "the R and C helper calls of the site are not one pair";
            var rTree = CallTree(c.RFlow, c.R.Body, rCall); var cTree = CallTree(c.CFlow, c.C.Body, cCall);
            if (rTree == null || cTree == null) return "the helper call arguments cannot be traced";
            var stray = h.Removed.FirstOrDefault(x => x != rCall && !rTree.Contains(x.Index)) ?? h.Added.FirstOrDefault(x => x != cCall && !cTree.Contains(x.Index));
            if (stray != null) return "'" + stray.Indexed + "' is not an argument of the helper call";
            return HelperArguments(rCall, cCall, c, h);
        }
        /// <summary>The call (satisfying isCall) that every instruction of a hunk side flows into through the stack (its
        /// argument), or null.</summary>
        static IlInstr ConsumingCall(StackFlow flow, IList<IlInstr> body, List<IlInstr> side, Func<IlInstr, bool> isCall)
        {
            if (flow == null || !flow.Ok || body == null || side.Count == 0) return null;
            IlInstr found = null;
            foreach (var x in side)
            {
                var seen = new HashSet<int>(); var todo = new Stack<int>(); todo.Push(x.Index); IlInstr hit = null;
                while (todo.Count > 0 && hit == null)
                    foreach (var k in flow.Consumers[todo.Pop()])
                    {
                        if (!seen.Add(k)) continue;
                        if (IsCall(body[k]) && isCall(body[k])) { hit = body[k]; break; }
                        todo.Push(k);
                    }
                if (hit == null || (found != null && found != hit)) return null;
                found = hit;
            }
            return found;
        }
        /// <summary>M1 B5b: CallTree plus the element stores of every array built in it (`newarr; (dup; ldc i; &lt;value&gt;;
        /// stelem.ref)*`): each dup's other consumer (the stelem.ref) and that store's index and value trees.</summary>
        static HashSet<int> CallTreeWithArrays(StackFlow flow, IList<IlInstr> body, IlInstr call)
        {
            var all = CallTree(flow, body, call);
            if (all == null) return null;
            var todo = new Stack<int>(all.Where(i => body[i].Op == "dup"));
            while (todo.Count > 0)
            {
                int dp = todo.Pop();
                foreach (var k in flow.Consumers[dp])
                {
                    if (k < 0 || k >= body.Count || body[k].Op != "stelem.ref" || !all.Add(k)) continue;
                    foreach (var set in flow.Popped[k].Skip(1))
                    {
                        var t = ArgTree(flow, body, set);
                        if (t == null) return null;
                        foreach (var x in t) if (all.Add(x.Index) && x.Op == "dup") todo.Push(x.Index);
                    }
                }
            }
            return all;
        }
        /// <summary>The instructions whose values flow into a call's arguments (receiver included).</summary>
        static HashSet<int> CallTree(StackFlow flow, IList<IlInstr> body, IlInstr call)
        {
            if (flow == null || !flow.Ok || call.Index >= flow.Popped.Length) return null;
            var all = new HashSet<int>();
            foreach (var set in flow.Popped[call.Index])
            {
                var t = ArgTree(flow, body, set);
                if (t == null) return null;
                foreach (var x in t) all.Add(x.Index);
            }
            return all;
        }
        static string HelperArguments(IlInstr rCall, IlInstr cCall, ClassContext c, Hunk h = null)
        {
            var rp = IlParse.ParamTypes(rCall.Operand); var cp = IlParse.ParamTypes(cCall.Operand);
            // M1 B5b (gap G-B5-2, the pin-table form of CoopDiag's helper): a HELPER row whose C key inserts one
            // System.Reflection.MethodBase parameter right after a String parameter (the pin-table key); every other
            // parameter keeps its type and position. The inserted argument is the typed target in place of the helper's
            // dictionary lookup of that key (PinTargetArgument).
            int inserted = -1;
            if (c.HelperPairs.TryGetValue(rCall.Operand, out var pairC) && pairC == cCall.Operand && cp.Count == rp.Count + 1)
                for (int j = 1; j < cp.Count && inserted < 0; j++)
                    if (cp[j] == "System.Reflection.MethodBase" && cp[j - 1] == "String" && rp.SequenceEqual(cp.Where((_, i) => i != j))) inserted = j;
            if (rp.Count != cp.Count && inserted < 0) return "the helper signature is reshaped (" + rp.Count + " -> " + cp.Count + " parameters): no positional form (a reviewed MANUAL row)";
            var ra = CallArgs(c.RFlow, rCall, out int rr); var ca = CallArgs(c.CFlow, cCall, out int cr);
            if (ra == null || ca == null || rr != cr) return "the arguments of '" + cCall.Indexed + "' cannot be traced";
            if (inserted >= 0)
            {
                var w = PinTargetArgument(rCall, cCall, c, ra, rr, ca, cr, inserted, h);
                if (w != null) return w;
            }
            for (int k = 0; k < cp.Count; k++)
            {
                if (k == inserted) continue;
                int rk = inserted >= 0 && k > inserted ? k - 1 : k;
                string at = "argument " + (k + 1) + " (" + cp[k] + ") of '" + cCall.Indexed + "'";
                var rt = ArgTree(c.RFlow, c.R.Body, ra[rr + rk]); var ct = ArgTree(c.CFlow, c.C.Body, ca[cr + k]);
                if (rt == null || ct == null) return at + " cannot be traced";
                if (cp[k] == "TwinCells.Platform.ModuleId")
                {
                    if (rp[rk] == "HarmonyLib.Harmony" || rp[rk] == cp[k]) continue;
                    return at + " replaces a " + rp[rk];
                }
                if (rp[rk] != cp[k]) return at + " was a " + rp[rk];
                if (cp[k] == "System.Type")
                {
                    // M1 B5b: an unchanged Type argument (the same expression on both sides: null, or a local holding a typeof,
                    // CoopDiag's `var t=typeof(CoopDiagTimers)`) needs no typeof conversion check
                    if (Canon(rt, c, true) == Canon(ct, c, false)) continue;
                    string Typeof(List<IlInstr> t, bool r)
                    {
                        if (t.Count == 2 && t[0].Op == "ldtoken" && IsTypeofCall(t[1])) return t[0].Operand;
                        if (r && t.Count == 1 && IsLoad(t[0]) && c.HelperTypes != null && c.HelperTypes.TryGetValue(t[0].Operand, out var bound)) return bound;
                        return null;
                    }
                    string rty = Typeof(rt, true), cty = Typeof(ct, false);
                    if (rty == null) return at + ": the R argument is neither a typeof nor a run-time Type field with a HELPER type binding row (parity-sigmap.tsv)";
                    if (cty == null || rty != cty) return at + " names " + (cty ?? "an expression") + ", the replaced argument names " + rty;
                    continue;
                }
                if (cp[k] == "String")
                {
                    string V(List<IlInstr> t) => t.Count == 1 && t[0].Op == "ldnull" ? "null" : t.Count == 1 && t[0].Op == "ldstr" ? "s:" + IlParse.LdstrValue(t[0]) : null;
                    string rv = V(rt), cv = V(ct);
                    if (rv != null || cv != null)
                    {
                        if (rv != cv) return at + " was " + (rv == null ? "an expression" : rv == "null" ? "null" : "\"" + rv.Substring(2) + "\"") + " and is " + (cv == null ? "an expression" : cv == "null" ? "null" : "\"" + cv.Substring(2) + "\"");
                        continue;
                    }
                }
                if (Canon(rt, c, true) != Canon(ct, c, false)) return at + " is another expression";
            }
            return null;
        }

        /// <summary>M1 B5b (gap G-B5-2 of engineering review: "HELPER has no positional form for a pin-table dictionary lookup").
        /// CoopDiag's helper `Patch(harmony, "frame", ..)` looked its target up in its pin table (CoopDiagPins.Methods[key]); the
        /// M1 helper takes the target typed, `Patch(harmony, "frame", HookHub.Method(typeof(ModEntry),
        /// nameof(ModEntry.OnFrameUpdate), typeof(double)), ..)`. At such a site the key argument stays the same constant, and
        /// the inserted argument (position <paramref name="at"/>) is exactly one HookHub target designator (Method, Ctor or
        /// Dccm) with constant arguments, whose target key equals the reviewed helper-pinkey row of that key and agrees with R's
        /// own pin-table row of the key (declaring type, member, parameter count: ReadPinTable). Every target designator the
        /// hunk adds lies in that argument.</summary>
        static string PinTargetArgument(IlInstr rCall, IlInstr cCall, ClassContext c, List<HashSet<int>> ra, int rr, List<HashSet<int>> ca, int cr, int at, Hunk h)
        {
            string where = "the target argument " + (at + 1) + " of '" + cCall.Indexed + "'";
            var rk = ArgTree(c.RFlow, c.R.Body, ra[rr + at - 1]);
            var key = rk != null && rk.Count == 1 ? IlParse.LdstrValue(rk[0]) : null;
            if (key == null) return where + ": the R key argument is not a constant string";
            if (!c.PinKeys.TryGetValue(key, out var expected)) return where + ": no helper-pinkey row " + c.ModuleIdValue.ToString("00", CultureInfo.InvariantCulture) + ":" + key + " (parity-rules.tsv)";
            if (c.PinTable == null) return where + ": R's pin table is not known (no helper-pintable constructor in this part's R methods)" + (c.PinTableError == null ? "" : ": " + c.PinTableError);
            if (c.PinTableError != null) return where + ": R's pin table: " + c.PinTableError;
            if (!c.PinTable.TryGetValue(key, out var row)) return where + ": R's pin table has no row " + key;
            var ct = ArgTree(c.CFlow, c.C.Body, ca[cr + at]);
            if (ct == null || ct.Count == 0) return where + " cannot be traced";
            var d = ct[ct.Count - 1];
            if (d.Op != "call" || Hub(c, d) != "target") return where + " is not a HookHub target designator";
            var got = DesignatorTargetKey(c.CFlow, c.C.Body, d, out var type, out var member, out var count);
            if (got == null) return where + ": the designator's arguments are not constants (typeof, a constant string, a typeof array)";
            if (got != expected) return where + " names " + got + ", the helper-pinkey row of " + key + " names " + expected;
            if (type != row.Type.Replace('+', '/') || member != row.Member || count != row.Params)
                return where + " names " + type + "::" + member + " with " + count + " parameter(s), R's pin-table row " + key + " names " + row.Type + "::" + row.Member + " with " + row.Params;
            var tree = new HashSet<int>(ct.Select(x => x.Index));
            // the elements of the designator's Type[] (stored through dup), where a by-reference type sits
            var elements = CallTreeWithArrays(c.CFlow, c.C.Body, d);
            if (elements != null) tree.UnionWith(elements);
            if (h != null)
                foreach (var x in h.Added.Where(x => (x.Op == "call" && Hub(c, x) == "target") || IsMakeByRefCall(x)))
                    if (!tree.Contains(x.Index)) return "'" + x.Indexed + "' is a target designator" + (IsMakeByRefCall(x) ? "'s by-reference type" : "") + " outside the inserted target argument";
            return null;
        }
        /// <summary>M1 B5b: the target key of a HookHub target designator with constant arguments, in the parts pass's form
        /// ("Type::Member(T1,T2)"; "Type::.ctor(..)"; "dccm:Type::Member(signature)"), with its declaring type, member name and
        /// parameter count; null when an argument is computed or the designator is another one.</summary>
        static string DesignatorTargetKey(StackFlow flow, IList<IlInstr> body, IlInstr d, out string type, out string member, out int count)
        {
            type = member = null; count = -1;
            var a = CallArgs(flow, d, out int recv);
            var ps = IlParse.ParamTypes(d.Operand);
            if (a == null || recv != 0) return null;
            var name = IlParse.MemberName(d.Operand);
            if (name == "Dccm")
            {
                if (ps.Count != 3 || a.Count != 3) return null;
                type = ConstString(body, a[0]); member = ConstString(body, a[1]); var sig = ConstString(body, a[2]);
                if (type == null || member == null || sig == null) return null;
                count = sig.Length == 0 ? 0 : TopLevelCount(sig);
                return "dccm:" + type + "::" + member + "(" + sig + ")";
            }
            if (name != "Method" && name != "Ctor") return null;
            type = TypeTokenOf(flow, body, a[0]);
            member = name == "Ctor" ? ".ctor" : (a.Count > 1 ? ConstString(body, a[1]) : null);
            var types = TypeArrayArg(flow, body, a, recv, ps, d.Index);
            if (type == null || member == null || types == null) return null;
            count = types.Length == 0 ? 0 : TopLevelCount(types);
            return type + "::" + member + "(" + types + ")";
        }
        /// <summary>The number of comma-separated items of a type list, commas inside generic arguments not counted.</summary>
        static int TopLevelCount(string list)
        {
            int n = 1, depth = 0;
            foreach (var ch in list) { if (ch == '<' || ch == '[') depth++; else if (ch == '>' || ch == ']') depth--; else if (ch == ',' && depth == 0) n++; }
            return n;
        }
        /// <summary>M1 B5b: R's pin-table rows of a part: every `newobj` of a helper-pintable constructor in an R method of the
        /// part's types, its key, declaring type, member and parameter count read from the constant arguments at the positions
        /// the row's extra names. A duplicate key or a non-constant argument is an error (the HELPER pin-table form then
        /// explains nothing).</summary>
        public static Dictionary<string, (string Type, string Member, int Params)> ReadPinTable(IlSide r, IEnumerable<string> partTypes, ParityRules rules, IDictionary<string, bool> staticOf, out string error)
        {
            error = null;
            var ctors = rules.All("helper-pintable").ToList();
            if (ctors.Count == 0) return null;
            var set = new HashSet<string>(partTypes, StringComparer.Ordinal);
            Dictionary<string, (string, string, int)> table = null;
            foreach (var kv in r.Methods.Where(m => set.Contains(IlSide.TypeOfKey(m.Key))))
                foreach (var m in kv.Value)
                {
                    StackFlow flow = null;
                    foreach (var x in m.Body)
                    {
                        if (x.Op != "newobj") continue;
                        var ctor = ctors.FirstOrDefault(cr => MemberKey(x) == cr.Key);
                        if (ctor.Key == null) continue;
                        var pos = ctor.Value.Split(',').Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : -1).ToArray();
                        if (pos.Length != 4 || pos.Any(p => p < 0)) { error = "helper-pintable " + ctor.Key + ": extra must be four argument positions"; return null; }
                        flow = flow ?? StackFlow.Of(m, staticOf, rules.All("call-instance").Select(k => k.Key).ToList());
                        var args = CallArgs(flow, x, out int recv);
                        if (args == null || pos.Any(p => recv + p >= args.Count)) { error = "a row of " + ctor.Key + " in " + m.Key + " cannot be traced"; return null; }
                        var key = ConstString(m.Body, args[recv + pos[0]]); var type = ConstString(m.Body, args[recv + pos[1]]); var member = ConstString(m.Body, args[recv + pos[2]]);
                        var pi = Single(m.Body, args[recv + pos[3]]); var pc = pi == null ? null : IlParse.LdcValue(pi);
                        if (key == null || type == null || member == null || pc == null) { error = "a row of " + ctor.Key + " in " + m.Key + " has a computed key, type, member or parameter count"; return null; }
                        table = table ?? new Dictionary<string, (string, string, int)>(StringComparer.Ordinal);
                        if (table.ContainsKey(key)) { error = "duplicate pin-table key " + key; return null; }
                        table[key] = (type, member, (int)pc.Value);
                    }
                }
            return table;
        }

        // ---------------------------------------------------------------------------------------------- metadata
        static readonly Regex ImplRx = new Regex(@";impl=([^;]*)", RegexOptions.CultureInvariant);
        static readonly Regex NullableAttr = new Regex(@"System\.Runtime\.CompilerServices\.Nullable(Context)?Attribute::\.ctor\|[^)]*\)\([^)]*\);?", RegexOptions.CultureInvariant);

        /// <summary>Method metadata: "same", "JITP", "DERIVED", "JITP+DERIVED", "COUNTER...", "ENTRY..." or null (unexplained).
        /// derivedOnly reports whether the derived part (maxstack, locals, InitLocals) differs.</summary>
        public static string ClassifyMeta(string rMeta, string cMeta, string mapping, out bool derived) => ClassifyMeta(rMeta, cMeta, mapping, false, out derived);
        /// <summary>entryOverride (review round 6, finding "ENTRY cannot explain the design's entry form"): the method is an
        /// entry-override row of a type whose base ENTRY changes (ClassContext.EntryTypes): its flags may drop Virtual (a
        /// sealed entry without ModBase cannot declare it virtual, CS0549) or gain Final|NewSlot (an interface
        /// implementation); every other metadata item stays the same.</summary>
        public static string ClassifyMeta(string rMeta, string cMeta, string mapping, bool entryOverride, out bool derived)
        {
            derived = false;
            if (rMeta == cMeta) return "same";
            Split(rMeta, out var rCore, out var rImpl, out var rDer);
            Split(cMeta, out var cCore, out var cImpl, out var cDer);
            derived = rDer != cDer;
            var parts = new List<string>();
            if (entryOverride && mapping == null && rCore != cCore)
            {
                var rf = Regex.Match(rCore, @"^flags=([^;]*)"); var cf = Regex.Match(cCore, @"^flags=([^;]*)");
                if (rf.Success && cf.Success && rCore.Substring(rf.Length) == cCore.Substring(cf.Length))
                {
                    var a = Flags(rf.Groups[1].Value); var b = Flags(cf.Groups[1].Value);
                    bool overrideOf = a.Contains("Virtual") && !a.Contains("NewSlot") && !a.Contains("Final") && !a.Contains("Abstract");
                    bool dropVirtual = overrideOf && b.SetEquals(a.Where(x => x != "Virtual"));
                    bool ifaceImpl = overrideOf && b.SetEquals(a.Concat(new[] { "Final", "NewSlot" }));
                    if (dropVirtual || ifaceImpl) { cCore = rCore; parts.Add("ENTRY"); }
                }
            }
            if (mapping == "COUNTER")
            {
                cCore = Regex.Replace(cCore, @"(;sig=[0-9A-F]{2}:[^(]*\([^;]*?)(?:,|(?<=\())Int32\)(?=;)", "$1)");
                cCore = Regex.Replace(cCore, @",?\d+:__tcCounterSub:[^\]]*?(?=,\d+:|\])", "");
                cCore = cCore.Replace("params=[,", "params=[");
                parts.Add("COUNTER");
            }
            if (mapping != null && mapping != "COUNTER")
            {
                rCore = Regex.Replace(NullableAttr.Replace(rCore, ""), @";sig=[^;]*;params=\[[^\]]*\]", ";sig=*;params=*");
                cCore = Regex.Replace(NullableAttr.Replace(cCore, ""), @";sig=[^;]*;params=\[[^\]]*\]", ";sig=*;params=*");
                rCore = rCore.Replace("attrs=[;", "attrs=[").Replace(";]", "]"); cCore = cCore.Replace("attrs=[;", "attrs=[").Replace(";]", "]");
                parts.Add(mapping);
            }
            if (rCore != cCore) return null;
            if (rImpl != cImpl)
            {
                // review round 6 (blocker "JITP never explains the attribute the parts pass adds"): ILTool prints
                // MethodImplAttributes with ToString(), and the enum has no [Flags]: NoInlining|NoOptimization (0x48) prints
                // "72". The impl value is decoded numerically (a name list or an integer) and JITP is exactly the R bits plus
                // NoInlining and NoOptimization (PartsPass.cs JitpFlags); anything else (AggressiveInlining added, a bit
                // dropped) is unexplained.
                var a = ImplBits(rImpl); var b = ImplBits(cImpl);
                if (a == null || b == null || b.Value != (a.Value | JitpBits) || a.Value == b.Value) return null;
                parts.Add("JITP");
            }
            if (derived) parts.Add("DERIVED");
            return parts.Count == 0 ? "same" : string.Join("+", parts);
        }
        /// <summary>NoInlining | NoOptimization, the bits the parts pass adds to every method of parts/ (D-M1-04).</summary>
        public const int JitpBits = 0x08 | 0x40;
        /// <summary>A MethodImplAttributes value as ILTool prints it: a name ("IL", "NoInlining"), a comma list of names, or
        /// the integer of a combination the enum does not name ("72"); null for anything else.</summary>
        public static int? ImplBits(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0) return 0;
            if (s.All(char.IsDigit)) return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
            int v = 0;
            foreach (var part in s.Split(','))
            {
                var name = part.Trim();
                if (name.Length == 0 || !Enum.GetNames(typeof(System.Reflection.MethodImplAttributes)).Contains(name, StringComparer.Ordinal)) return null;
                v |= (int)(System.Reflection.MethodImplAttributes)Enum.Parse(typeof(System.Reflection.MethodImplAttributes), name, false);
            }
            return v;
        }
        static void Split(string meta, out string core, out string impl, out string der)
        {
            var m = ImplRx.Match(meta); impl = m.Success ? m.Groups[1].Value : "";
            int at = meta.IndexOf(";maxstack=", StringComparison.Ordinal);
            der = at >= 0 ? meta.Substring(at) : "";
            core = ImplRx.Replace(at >= 0 ? meta.Substring(0, at) : meta, ";impl=*", 1);
        }
        static HashSet<string> Flags(string s) => new HashSet<string>(s.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0 && x != "IL" && x != "Managed"), StringComparer.Ordinal);

        /// <summary>The derived part of method metadata: maxstack, initlocals and the local types (top-level comma list).</summary>
        static void Derived(string meta, out string maxstack, out string initlocals, out List<string> locals)
        {
            maxstack = Regex.Match(meta ?? "", @";maxstack=([^;]*)").Groups[1].Value;
            initlocals = Regex.Match(meta ?? "", @";initlocals=([^;]*)").Groups[1].Value;
            locals = new List<string>();
            var lm = Regex.Match(meta ?? "", @";locals=\[(.*)\]");
            if (!lm.Success || lm.Groups[1].Value.Length == 0) return;
            var s = lm.Groups[1].Value; int depth = 0; var cur = new StringBuilder();
            foreach (var ch in s)
            {
                if (ch == '<' || ch == '[' || ch == '(') depth++;
                else if (ch == '>' || ch == ']' || ch == ')') depth--;
                if (ch == ',' && depth == 0) { locals.Add(cur.ToString()); cur.Clear(); continue; }
                cur.Append(ch);
            }
            locals.Add(cur.ToString());
        }

        /// <summary>Review round 3 (finding "DERIVED accepts a local type change or an initlocals change when the only body
        /// hunk is COUNTER"): beyond maxstack, the derived metadata may differ only as the explained hunks make it: a local
        /// both sides use keeps its type (or changes along a local-type-change row whose class explains a hunk of the
        /// method, or from a gate-type to FaultGate under GATE); a local only R has is used only by removed instructions of
        /// explained hunks of a class that removes code (not COUNTER, REPORT, BREADCRUMB); a local only C has is used, and
        /// only by added instructions of explained BREADCRUMB hunks (the return-value carrier); initlocals changes only when
        /// one side has no locals and every local of the other is such a removed or added local. Null = explained.</summary>
        public static string DerivedLocals(IlMethod r, IlMethod c, ClassContext ctx, List<Hunk> hunks)
        {
            Derived(r.Meta, out _, out var rInit, out var rl);
            Derived(c.Meta, out _, out var cInit, out var cl);
            var d = ctx?.Diff;
            if (d == null) return "no alignment";
            var classes = new HashSet<string>(hunks.Where(h => h.Class != null).SelectMany(h => h.Class.Split('+')), StringComparer.Ordinal);
            foreach (var kv in d.LocalR2C)
            {
                if (kv.Key >= rl.Count || kv.Value >= cl.Count) return "local V" + kv.Key + " is not in the locals list";
                string tr = rl[kv.Key], tc = cl[kv.Value];
                if (tr == tc) continue;
                var cls = ctx.Rules?.Extra("local-type-change", tr + ">" + tc);
                bool gate = tc == FaultGateType && ctx.Rules != null && ctx.Rules.Has("gate-type", tr) && classes.Contains("GATE");
                if (!(cls != null && classes.Contains(cls)) && !gate) return "local V" + kv.Key + " changes type " + tr + " -> " + tc;
            }
            bool UsesOnly(IlMethod m, int local, bool removed, Func<string, bool> classOk)
            {
                bool any = false;
                foreach (var x in m.Body.Where(y => y.Local == local))
                {
                    any = true;
                    var h = hunks.FirstOrDefault(k => k.Kind == "body" && k.Class != null && (removed ? k.Removed : k.Added).Contains(x));
                    if (h == null || !h.Class.Split('+').Any(classOk)) return false;
                }
                return any;
            }
            var removedLocals = Enumerable.Range(0, rl.Count).Where(i => !d.LocalR2C.ContainsKey(i)).ToList();
            var addedLocals = Enumerable.Range(0, cl.Count).Where(i => !d.LocalC2R.ContainsKey(i)).ToList();
            // locals no instruction of either side uses pair in order and keep their type
            var rUnused = removedLocals.Where(i => !r.Body.Any(x => x.Local == i)).ToList();
            var cUnused = addedLocals.Where(i => !c.Body.Any(x => x.Local == i)).ToList();
            for (int k = 0; k < Math.Min(rUnused.Count, cUnused.Count); k++)
            {
                if (rl[rUnused[k]] != cl[cUnused[k]]) return "unused local V" + rUnused[k] + " changes type " + rl[rUnused[k]] + " -> " + cl[cUnused[k]];
                removedLocals.Remove(rUnused[k]); addedLocals.Remove(cUnused[k]);
            }
            foreach (var i in removedLocals)
                if (!UsesOnly(r, i, true, k => k != "COUNTER" && k != "REPORT" && k != "BREADCRUMB" && k != "JITP")) return "R local V" + i + " (" + rl[i] + ") is removed, but not only by explained code removals";
            foreach (var i in addedLocals)
                if (!UsesOnly(c, i, false, k => k == "BREADCRUMB")) return "C local V" + i + " (" + cl[i] + ") is added, but is no breadcrumb return-value carrier";
            if (rInit != cInit)
            {
                bool rNone = rl.Count == 0 && cl.Count == addedLocals.Count, cNone = cl.Count == 0 && rl.Count == removedLocals.Count;
                if (!rNone && !cNone) return "initlocals changes " + rInit + " -> " + cInit;
            }
            return null;
        }

        /// <summary>A flags change that only widens access (private member made internal or wider).</summary>
        public static bool IsAccessWidening(string rMeta, string cMeta)
        {
            var rf = Regex.Match(rMeta, @"^flags=([^;]*)"); var cf = Regex.Match(cMeta, @"^flags=([^;]*)");
            if (!rf.Success || !cf.Success) return false;
            if (rMeta.Substring(rf.Length) != cMeta.Substring(cf.Length)) return false;
            var access = new[] { "PrivateScope", "Private", "FamANDAssem", "Assembly", "Family", "FamORAssem", "Public" };
            var a = Flags(rf.Groups[1].Value); var b = Flags(cf.Groups[1].Value);
            string accA = access.LastOrDefault(a.Contains) ?? "PrivateScope", accB = access.LastOrDefault(b.Contains) ?? "PrivateScope";
            a.ExceptWith(access); b.ExceptWith(access);
            return a.SetEquals(b) && Array.IndexOf(access, accB) > Array.IndexOf(access, accA);
        }

        /// <summary>Type metadata: the ENTRY change (base = an entry-base row of parity-rules.tsv -> System.Object) is
        /// explained (review round 3: the base was any type named *.ModBase).</summary>
        public static string ClassifyTypeMeta(string rMeta, string cMeta, ParityRules rules)
        {
            if (rMeta == cMeta) return "same";
            if (rules == null) return null;
            foreach (var b in rules.All("entry-base"))
                if (rMeta.Replace(";base=" + b.Key + ";", ";base=System.Object;") == cMeta && rMeta.Contains(";base=" + b.Key + ";")) return "ENTRY";
            return null;
        }
    }

    // ==================================================================================================================
    // The gate
    // ==================================================================================================================
    public sealed class ParityInput
    {
        public IlSide R, C;
        /// <summary>type-origin.tsv lines of C (build) and R (R-opt), type-files.tsv lines of R-opt.</summary>
        public IList<string> COrigins = new string[0], ROrigins = new string[0], RTypeFiles = new string[0];
        /// <summary>parts.tsv of R-opt (folder, Alpha2 name).</summary>
        public IList<string> PartNames = new string[0];
        public IList<string> OrderLines = new string[0], PatchMethodsLines = new string[0], AllowlistLines = new string[0], SigmapLines = new string[0];
        /// <summary>build/transpilers.tsv (review round 4: REPORT explains Matched only inside a reported transpiler; empty
        /// before B3 creates the file).</summary>
        public IList<string> TranspilerLines = new string[0];
        public bool M1Exit, UpdateHashes;
        /// <summary>build/gates/parity-rules.tsv and build/hookhub-api.tsv (review round 3: the reviewed lists; empty or
        /// malformed = a gate error).</summary>
        public IList<string> RulesLines = new string[0], HookHubApiLines = new string[0];
        /// <summary>M1 B5a (gap G4-B5-3): the SRC files of R-opt with their SHA-256, the `src parts/NN-X/File.cs HEX` lines of
        /// R-opt's key.txt (G-PARITY.ps1 checks key.txt against the key Build-ParityRef returned). Null = not checked (the
        /// unit tests that build no R-opt); G-PARITY.ps1 always passes them.</summary>
        public IList<string> SrcLines;
    }

    public sealed class ParityResult
    {
        public List<string> Report = new List<string>();
        public List<string> Summary = new List<string>();
        public List<string> Errors = new List<string>();
        public bool Pass;
        public int Parts, Unexplained, Allowlist, Unused;
        public string Verdict;
        public string UpdatedAllowlist;
    }

    public static class ParityGate
    {
        sealed class AllowRow { public string Kind, Key, TcHash, RefHash, Classes, Part, Note, Line; public int LineNo; public bool Used; }

        public static string Hash16(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 16);

        static Dictionary<string, string> ReadOrigins(IEnumerable<string> lines, List<string> errors, string what)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var l in lines)
            {
                if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.Split('\t');
                if (c.Length != 2) { errors.Add(what + ": malformed line: " + l); continue; }
                d[c[0]] = c[1];
            }
            return d;
        }
        static string OuterOrigin(string type, Dictionary<string, string> origins)
        {
            var top = type.Split('/')[0];
            return origins.TryGetValue(top, out var o) ? o : null;
        }

        public static ParityResult Run(ParityInput input)
        {
            var res = new ParityResult();
            var cOrig = ReadOrigins(input.COrigins, res.Errors, "build type-origin.tsv");
            var rOrig = ReadOrigins(input.ROrigins, res.Errors, "R-opt type-origin.tsv");
            var rFiles = ReadOrigins(input.RTypeFiles, res.Errors, "R-opt type-files.tsv");
            var names = ReadOrigins(input.PartNames, res.Errors, "R-opt parts.tsv");
            // review round 3: the reviewed lists; without them no hunk is explained, and the gate fails
            var rules = ParityRules.Parse(input.RulesLines, input.HookHubApiLines);
            res.Errors.AddRange(rules.Errors);
            if (rules.RuleRows == 0 || rules.HubRows == 0) res.Errors.Add("build/gates/parity-rules.tsv or build/hookhub-api.tsv is empty or missing (the reviewed plumbing lists)");
            // the parts present in the build
            var present = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var kv in cOrig)
            {
                if (!kv.Value.Contains("parts/")) continue;
                if (kv.Value.Contains("+")) { res.Errors.Add("type " + kv.Key + " is declared under several origins (" + kv.Value + "); a part type must live in one parts/ folder"); continue; }
                present.Add(kv.Value);
            }
            // order.tsv deleted files (DROP)
            var deleted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var l in input.OrderLines)
            {
                if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.TrimEnd('\r').Split('\t');
                if (c.Length >= 5 && c[4] == "deleted") deleted.Add("parts/" + c[1] + "/" + c[2]);
            }
            // M1 B5a (gap G4-B5-3, B4 review R1-F10: the SRC SHA-256 of an `edited` or `deleted` row was checked for its hex
            // form only; mutant m21 passed): that column must be the hash of that SRC file (R-opt's key.txt), and a `new`
            // file must have no SRC file of that name. `unchanged` rows stay the parts pass's check (the file itself, raw or
            // with either line ending, against the column)
            if (input.SrcLines != null)
            {
                var srcHash = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var l in input.SrcLines)
                {
                    var m = Regex.Match(l ?? "", "^src (parts/[^ ]+) ([0-9A-F]{64})$");
                    if (m.Success) srcHash[m.Groups[1].Value] = m.Groups[2].Value;
                }
                if (srcHash.Count == 0) res.Errors.Add("R-opt key.txt lists no SRC part file (gap G4-B5-3: parts/order.tsv's SRC column cannot be checked)");
                int ln = 0;
                foreach (var l in input.OrderLines)
                {
                    ln++;
                    if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                    var c = l.TrimEnd('\r').Split('\t');
                    if (c.Length < 5) continue;   // the build's order check owns the row shape
                    var rel = "parts/" + c[1] + "/" + c[2];
                    bool known = srcHash.TryGetValue(rel, out var want);
                    if (c[4] == "edited" || c[4] == "deleted")
                    {
                        if (!known) res.Errors.Add("parts/order.tsv:" + ln + ": " + rel + " is " + c[4] + " but is no SRC file of R-opt");
                        else if (!string.Equals(c[3], want, StringComparison.Ordinal)) res.Errors.Add("parts/order.tsv:" + ln + ": " + rel + " (" + c[4] + ") has SRC SHA-256 " + c[3] + ", the SRC file's is " + want);
                    }
                    else if (c[4] == "new" && known) res.Errors.Add("parts/order.tsv:" + ln + ": " + rel + " is new but SRC has that file (" + want + ")");
                }
            }
            // multi-target methods: patch-methods.tsv rows with sub 0 (columns slot, sub, part, kind, method, target)
            var multi = new HashSet<string>(StringComparer.Ordinal);
            var counterEntries = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            // review round 4: every counted method (COUNTER only at the entry of one of them) and every reported transpiler
            // (REPORT only inside one of them, build/transpilers.tsv columns slot, part, transpiler, target, expected, mode)
            var counted = new HashSet<string>(StringComparer.Ordinal);
            // M1 B5a: the native-hook probes with their part number (ProbeForm)
            var probes = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var l in input.PatchMethodsLines)
            {
                if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.Split('\t');
                if (c.Length >= 5 && c[1] == "0") multi.Add(c[4]);
                if (c.Length >= 5 && int.TryParse(c[1], NumberStyles.None, CultureInfo.InvariantCulture, out int sub) && sub > 0)
                {
                    if (!counterEntries.TryGetValue(c[4], out var subs)) counterEntries[c[4]] = subs = new List<int>();
                    subs.Add(sub);
                }
                if (c.Length >= 5 && c[0] != "slot") counted.Add(c[4]);
                if (c.Length >= 5 && c[3] == "probe" && c[2].Length >= 2 && int.TryParse(c[2].Substring(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int pn)) probes[c[4]] = pn;
            }
            // M1 B3a (gap G-B3-3, finding R5-COUNTER-2): patch-methods.tsv names a counted method by Type::Name; COUNTER keys it
            // with its signature: the one method of the build with that type and name (normalised key Type::Name|Sig). A
            // counted name that the type overloads resolves to no method, so a Hit at the entry of any overload is unexplained
            // (fail closed; the parts pass inserts every counter, and a part batch that needs an overloaded counted name splits
            // or renames it).
            var countedMethods = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ck in counted)
            {
                var hits = input.C.Methods.Where(kv => { var b = kv.Key.IndexOf('|'); var tn = b < 0 ? kv.Key : kv.Key.Substring(0, b); return tn == ck || tn.Replace('/', '.') == ck; }).ToList();
                if (hits.Count == 1 && hits[0].Value.Count == 1) countedMethods.Add(hits[0].Key);
            }
            var reported = new HashSet<string>(StringComparer.Ordinal);
            var reportedMulti = new HashSet<string>(StringComparer.Ordinal);
            foreach (var l in input.TranspilerLines)
            {
                if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.TrimEnd('\r').Split('\t');
                // M1 B7a (gap G3-P-4): a second reported row of one transpiler (another target) makes it multi
                if (c.Length >= 6 && c[5] == "reported" && !reported.Add(c[2])) reportedMulti.Add(c[2]);
            }
            // sigmap rows: part, class, R key, C key, note
            var sig = new List<string[]>();
            foreach (var l in input.SigmapLines)
            {
                if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.Split('\t');
                if (c.Length < 4 || Array.IndexOf(IlClassify.AllClasses, c[1]) < 0) { res.Errors.Add("parity-sigmap.tsv: malformed line: " + l); continue; }
                sig.Add(c);
            }
            // allowlist
            var rows = new Dictionary<string, AllowRow>(StringComparer.Ordinal);
            int lineNo = 0;
            foreach (var l in input.AllowlistLines)
            {
                lineNo++;
                if (string.IsNullOrWhiteSpace(l) || l.StartsWith("#", StringComparison.Ordinal)) continue;
                var c = l.TrimEnd('\r').Split('\t');
                if (c.Length < 6 || c.Length > 7) { res.Errors.Add("parity-allowlist.txt:" + lineNo + ": 6 or 7 columns expected (kind, key, tcHash, refHash, classes, part[, note])"); continue; }
                var row = new AllowRow { Kind = c[0], Key = c[1], TcHash = c[2], RefHash = c[3], Classes = c[4], Part = c[5], Note = c.Length > 6 ? c[6] : "", Line = l.TrimEnd('\r'), LineNo = lineNo };
                foreach (var cl in row.Classes.Split('+')) if (Array.IndexOf(IlClassify.AllClasses, cl) < 0) res.Errors.Add("parity-allowlist.txt:" + lineNo + ": unknown class " + cl);
                if (row.Classes.Split('+').Contains("MANUAL") && row.Note.Trim().Length == 0) res.Errors.Add("parity-allowlist.txt:" + lineNo + ": a MANUAL row needs a reviewer note");
                if (row.Classes.Split('+').Contains("TRANSITIONAL") && input.M1Exit) res.Errors.Add("parity-allowlist.txt:" + lineNo + ": TRANSITIONAL is forbidden with -M1Exit");
                var k = row.Kind + "\t" + row.Key;
                if (rows.ContainsKey(k)) res.Errors.Add("parity-allowlist.txt:" + lineNo + ": duplicate entry " + k); else rows[k] = row;
            }
            res.Allowlist = rows.Count;
            // static or instance, for every method either dump defines (StackFlow; a key both define the same way)
            var staticOf = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var side in new[] { input.R, input.C })
                foreach (var kv in side.Methods)
                    foreach (var mm in kv.Value)
                    {
                        var fm = Regex.Match(mm.Meta, @"^flags=([^;]*)");
                        if (fm.Success) staticOf[kv.Key] = fm.Groups[1].Value.Split(',').Any(f => f.Trim() == "Static");
                    }
            var hashUpdates = new Dictionary<string, (string tc, string rf)>(StringComparer.Ordinal);
            int totalUnexplained = 0;
            // Alpha2 part name -> NN (R-opt parts.tsv: folder NN-X -> name), for the ModuleId of ModuleHost.Present/TypeIfPresent
            var partNumbers = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in names)
                if (kv.Key.Length >= 2 && int.TryParse(kv.Key.Substring(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var pn)) partNumbers[kv.Value] = pn;

            foreach (var part in present)
            {
                var folder = part.Substring("parts/".Length);
                var nn = folder.Length >= 2 ? folder.Substring(0, 2) : folder;
                names.TryGetValue(folder, out var alpha2);
                var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
                int methods = 0, identical = 0, explained = 0, unexplained = 0;
                var lines = new List<string>();
                void Count(string cls) { foreach (var x in cls.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries)) counts[x] = counts.TryGetValue(x, out var v) ? v + 1 : 1; }
                bool Explain(string kind, string key, string tcContent, string refContent, string why, Func<AllowRow, string> validate = null)
                {
                    string tc = tcContent == null ? "-" : Hash16(tcContent), rf = refContent == null ? "-" : Hash16(refContent);
                    if (rows.TryGetValue(kind + "\t" + key, out var row))
                    {
                        row.Used = true;
                        if (input.UpdateHashes) hashUpdates[kind + "\t" + key] = (tc, rf);
                        else if (row.TcHash != tc || row.RefHash != rf) { lines.Add("  HASH " + kind + "\t" + key + "\ttc " + tc + " ref " + rf + " (allowlist " + row.TcHash + " " + row.RefHash + ")"); unexplained++; return false; }
                        if (row.Part != nn) { lines.Add("  PART " + kind + "\t" + key + "\tallowlist part " + row.Part + ", found in " + nn); unexplained++; return false; }
                        var bad = validate?.Invoke(row);
                        if (bad != null) { lines.Add("  CLASS " + kind + "\t" + key + "\t" + bad); unexplained++; return false; }
                        foreach (var cl in row.Classes.Split('+')) Count(cl);
                        lines.Add("  allowlisted " + kind + "\t" + key + "\t" + row.Classes);
                        return true;
                    }
                    lines.Add("  UNEXPLAINED " + kind + "\t" + key + "\t" + tc + "\t" + rf + "\t" + why);
                    unexplained++;
                    return false;
                }
                bool InPart(string type, Dictionary<string, string> o) => OuterOrigin(type, o) == part;
                var rTypes = new SortedSet<string>(input.R.Types.Where(t => InPart(t, rOrig)), StringComparer.Ordinal);
                var cTypes = new SortedSet<string>(input.C.Types.Where(t => InPart(t, cOrig)), StringComparer.Ordinal);
                string TypeContent(IlSide s, string t)
                {
                    var sb = new StringBuilder("T " + t + "\n" + (s.TypeMeta.TryGetValue(t, out var m) ? m : ""));
                    foreach (var kv in s.Fields.Where(f => IlSide.TypeOfKey(f.Key) == t).OrderBy(f => f.Key, StringComparer.Ordinal)) sb.Append("\nF ").Append(kv.Key).Append('\n').Append(kv.Value);
                    foreach (var kv in s.Methods.Where(f => IlSide.TypeOfKey(f.Key) == t).OrderBy(f => f.Key, StringComparer.Ordinal))
                        foreach (var mm in kv.Value) sb.Append("\nM ").Append(kv.Key).Append('\n').Append(mm.Content());
                    return sb.ToString();
                }
                foreach (var t in rTypes.Where(t => !cTypes.Contains(t)))
                    Explain("type-removed", t, null, TypeContent(input.R, t), "type removed", row =>
                    {
                        // review round 4 (finding "structural rows accept any class label"): a removed type is DROP (its file
                        // deleted in parts/order.tsv) or MANUAL with a note; no other class explains a structural row
                        var cl = row.Classes.Split('+');
                        if (cl.Contains("MANUAL")) return null;
                        // M1 B2c (infra.md 4.4 "replaced gate classes"): an old gate type (a gate-type row, or nested in one)
                        // that the part no longer has is GATE; its file stays (rules, checks)
                        if (cl.Length == 1 && cl[0] == "GATE") return rules.TypeListed("gate-type", t) ? null : "a type-removed row labels " + t + " GATE, which no gate-type row of parity-rules.tsv lists";
                        if (!cl.Contains("DROP")) return "a type-removed row needs DROP (with its file 'deleted' in parts/order.tsv), GATE for an old gate type, or MANUAL with a note, not " + row.Classes;
                        foreach (var x in cl.Where(x => x != "DROP"))
                            if (!((x == "PROXYV" && rules.TypeListed("proxyv-type", t)) || (x == "PIN" && rules.TypeListed("pin-type", t))))
                                return "a type-removed row labels " + t + " " + x + ", which no " + x.ToLowerInvariant() + "-type row of parity-rules.tsv lists";
                        var top = t.Split('/')[0];
                        if (!rFiles.TryGetValue(top, out var files)) return "DROP: no R-opt source file known for " + top;
                        var notDeleted = files.Split('+').Where(f => !deleted.Contains(f)).ToList();
                        return notDeleted.Count == 0 ? null : "DROP: " + string.Join(", ", notDeleted) + " not 'deleted' in parts/order.tsv";
                    });
                foreach (var t in cTypes.Where(t => !rTypes.Contains(t))) Explain("type-added", t, TypeContent(input.C, t), null, "type added (no new type may appear under parts/)", row => StructuralRow("type-added", t, null, row.Classes, rules));
                var both = cTypes.Where(rTypes.Contains).ToList();
                var entryTypes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var t in both)
                {
                    input.R.TypeMeta.TryGetValue(t, out var rm); input.C.TypeMeta.TryGetValue(t, out var cm);
                    // Normalisation drops the closure's method ordinal. A generated entry can change the sort
                    // order of the raw ordinals, so compare the exact multiset of metadata for that key.
                    if (rm != cm && rm != null && cm != null && t.Contains("/<>c__DisplayClass#_", StringComparison.Ordinal) &&
                        rm.Split("\n#\n").OrderBy(x => x, StringComparer.Ordinal)
                            .SequenceEqual(cm.Split("\n#\n").OrderBy(x => x, StringComparer.Ordinal)))
                        continue;
                    var cls = IlClassify.ClassifyTypeMeta(rm ?? "", cm ?? "", rules);
                    if (cls == "ENTRY") { Count("ENTRY"); entryTypes.Add(t); }
                    else if (cls == null) Explain("type-meta", t, cm, rm, "type metadata changed", row => StructuralRow("type-meta", t, rm, row.Classes, rules));
                }
                var bothSet = new HashSet<string>(both, StringComparer.Ordinal);
                // fields, properties, events
                void Members(Dictionary<string, string> rs, Dictionary<string, string> cs, string what)
                {
                    // M1 B2c: the type of the field with the same owner and name on the other side (GATE's retyped gate field)
                    string FieldTypeIn(Dictionary<string, string> side, string ownerName)
                    {
                        if (what != "field") return null;
                        var hit = side.Keys.Where(k => k.StartsWith(ownerName + ":", StringComparison.Ordinal)).ToList();
                        return hit.Count == 1 ? hit[0].Substring(ownerName.Length + 1) : null;
                    }
                    foreach (var k in rs.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k)) && !cs.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal)) Explain(what + "-removed", k, null, rs[k], what + " removed", row => StructuralRow(what + "-removed", k, rs[k], row.Classes, rules, n => FieldTypeIn(cs, n), what == "field" ? cs.Keys : null));
                    foreach (var k in cs.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k)) && !rs.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal)) Explain(what + "-added", k, cs[k], null, what + " added", row => StructuralRow(what + "-added", k, cs[k], row.Classes, rules, n => FieldTypeIn(rs, n), what == "field" ? rs.Keys : null));
                    foreach (var k in cs.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k)) && rs.ContainsKey(k) && rs[k] != cs[k]).OrderBy(k => k, StringComparer.Ordinal))
                    {
                        var rk = rs[k]; var ck = cs[k];
                        Explain(what + "-meta", k, ck, rk, what + " metadata changed", row =>
                            row.Classes.Split('+').Any(x => x == "MANUAL") || IlClassify.IsAccessWidening(rk, ck) ? null : "only an access widening is accepted without MANUAL");
                    }
                }
                Members(input.R.Fields, input.C.Fields, "field");
                Members(input.R.Props, input.C.Props, "property");
                Members(input.R.Events, input.C.Events, "event");
                // methods: signature map R key -> (C key, class)
                var map = new Dictionary<string, (string c, string cls)>(StringComparer.Ordinal);
                foreach (var s in sig.Where(s => s[0] == nn && !IsTypeBinding(s) && s[1] != "REFL" && !IsTargetBinding(s))) map[IlNorm.Name(s[2])] = (IlNorm.Name(s[3]), s[1]);
                var multiKeys = new HashSet<string>(StringComparer.Ordinal);
                var entries = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ck in input.C.Methods.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k))))
                {
                    var type = IlSide.TypeOfKey(ck);
                    var name = ck.Substring(ck.IndexOf("::", StringComparison.Ordinal) + 2).Split('|')[0];
                    var tm = type + "::" + name;
                    if (!multi.Contains(tm.Replace('/', '.')) && !multi.Contains(tm)) continue;
                    var rk = Regex.Replace(ck, @"(?:,|(?<=\())Int32\)$", ")");
                    if (rk == ck || !input.R.Methods.ContainsKey(rk) || input.C.Methods.ContainsKey(rk)) continue;
                    map[rk] = (ck, "COUNTER");
                    multiKeys.Add(ck);
                    if (!counterEntries.TryGetValue(tm, out var subs) && !counterEntries.TryGetValue(tm.Replace('/', '.'), out subs)) continue;
                    string sigText = rk.Substring(rk.IndexOf('|'));
                    foreach (int sub in subs)
                    {
                        string entry = type + "::__tcCounter_" + name + "_" + sub.ToString(CultureInfo.InvariantCulture) + sigText;
                        if (input.C.Methods.TryGetValue(entry, out var ec) && ec.Count == 1 && !input.R.Methods.ContainsKey(entry) &&
                            IsCounterEntry(ec[0], ck, sub, IlParse.ParamCount(rk)))
                            entries.Add(entry);
                    }
                }
                // M1 B5b: a method whose signature names an old gate type (a lambda over gates, CoopDiagHooks.Counters) is the method
                // of the retyped key (IlClassify.Retype); its body is compared under GATE
                foreach (var rk in input.R.Methods.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k)) && !input.C.Methods.ContainsKey(k) && !map.ContainsKey(k)).ToList())
                {
                    var ck = IlClassify.Retype(rk, rules);
                    if (ck != rk && input.C.Methods.ContainsKey(ck) && !input.R.Methods.ContainsKey(ck)) map[rk] = (ck, "GATE");
                }
                foreach (var t in both)
                {
                    // review round 3: the entry constructor's parameter is the entry-param type of parity-rules.tsv (was any *.ModInfo)
                    var rk = input.R.Methods.Keys.FirstOrDefault(k => IlSide.TypeOfKey(k) == t && rules.All("entry-param").Any(p => k.EndsWith("::.ctor|Void(" + p.Key + ")", StringComparison.Ordinal)));
                    var ck = t + "::.ctor|Void()";
                    if (rk != null && input.C.Methods.ContainsKey(ck) && !input.R.Methods.ContainsKey(ck)) map[rk] = (ck, "ENTRY");
                }
                var ctx = new ClassContext { MultiTargetKeys = multiKeys, M1Exit = input.M1Exit, StaticOf = staticOf, ModuleIdValue = int.TryParse(nn, NumberStyles.None, CultureInfo.InvariantCulture, out var mid) ? mid : 0,
                    RTypeOrigins = rOrig, PartNumbers = partNumbers, Rules = rules, COrigins = cOrig, CountedKeys = counted, CountedMethods = countedMethods, ReportedTranspilers = reported, ReportedMultiTranspilers = reportedMulti, EntryTypes = entryTypes, ProbeParts = probes };
                foreach (var s in sig.Where(s => s[0] == nn && s[1] == "HELPER"))
                {
                    if (IsTypeBinding(s)) { ctx.HelperTypes[IlNorm.Name(s[2]).Replace("|:", ":")] = IlNorm.Name(s[3]); continue; }
                    ctx.HelperKeys.Add(IlNorm.Name(s[2])); ctx.HelperKeys.Add(IlNorm.Name(s[3]));
                    // M1 B5b (gap G-B5-2): the pin-table form inserts one parameter; its R calls keep their R key (see below)
                    if (IlParse.ParamTypes(IlNorm.Name(s[3])).Count == IlParse.ParamTypes(IlNorm.Name(s[2])).Count + 1) ctx.HelperPairs[IlNorm.Name(s[2])] = IlNorm.Name(s[3]);
                }
                // M1 B5b (gap G-B5-2): the reviewed key -> target rows of this part, and R's own pin table they are checked against
                foreach (var kv in rules.All("helper-pinkey"))
                    if (kv.Key.StartsWith(nn + ":", StringComparison.Ordinal)) ctx.PinKeys[kv.Key.Substring(nn.Length + 1)] = kv.Value;
                if (ctx.PinKeys.Count > 0) ctx.PinTable = IlClassify.ReadPinTable(input.R, rTypes, rules, staticOf, out ctx.PinTableError);
                // review round 4: REFL bindings (a cached reflection field -> the typed member it held)
                foreach (var s in sig.Where(s => s[0] == nn && s[1] == "REFL")) ctx.ReflBindings[IlNorm.Name(s[2]).Replace("|:", ":")] = IlNorm.Name(s[3]);
                // M1 B10a: TARGET type bindings (a run-time Type field -> the type of the typeof that replaces a lookup in it)
                foreach (var s in sig.Where(s => s[0] == nn && IsTargetBinding(s))) ctx.TargetTypes[IlNorm.Name(s[2]).Replace("|:", ":")] = IlNorm.Name(s[3]);
                var operandMap = map.Where(kv => !ctx.HelperPairs.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value.c, StringComparer.Ordinal);
                var rKeys = input.R.Methods.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k))).ToList();
                var cKeys = new HashSet<string>(input.C.Methods.Keys.Where(k => bothSet.Contains(IlSide.TypeOfKey(k))), StringComparer.Ordinal);
                var matchedC = new HashSet<string>(StringComparer.Ordinal);
                foreach (var rk in rKeys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    string ck = map.TryGetValue(rk, out var mp) ? mp.c : rk;
                    string mapping = map.TryGetValue(rk, out mp) ? mp.cls : null;
                    var rl = input.R.Methods[rk];
                    if (!cKeys.Contains(ck)) { foreach (var m in rl) Explain("method-removed", rk, null, m.Content(), "method removed", row => StructuralRow("method-removed", rk, null, row.Classes, rules)); continue; }
                    matchedC.Add(ck);
                    var cl = input.C.Methods[ck];
                    for (int i = 0; i < Math.Max(rl.Count, cl.Count); i++)
                    {
                        if (i >= rl.Count) { Explain("method-added", ck, cl[i].Content(), null, "method added (normalised key shared)", row => StructuralRow("method-added", ck, null, row.Classes, rules)); continue; }
                        if (i >= cl.Count) { Explain("method-removed", rk, null, rl[i].Content(), "method removed (normalised key shared)", row => StructuralRow("method-removed", rk, null, row.Classes, rules)); continue; }
                        methods++;
                        var r = Remap(rl[i], operandMap); var c = cl[i];
                        var outcome = CompareMethod(r, c, mapping, ctx, out var hunks, out var metaCls);
                        if (outcome == "identical") { identical++; continue; }
                        if (outcome == "explained")
                        {
                            explained++;
                            foreach (var h in hunks) Count(h.Class);
                            foreach (var x in metaCls.Split('+')) if (x != "same" && x.Length > 0) Count(x);
                            if (rows.ContainsKey("method-changed\t" + ck)) Explain("method-changed", ck, c.Content(), r.Content(), "pinned explained method", row =>
                                row.Classes.Split('+').Contains("MANUAL") || hunks.All(h => h.Class.Split('+').All(x => row.Classes.Split('+').Contains(x))) ? null : "its hunks are " + string.Join(",", hunks.Select(h => h.Class).Distinct()));
                            continue;
                        }
                        var detail = string.Join("\n    ", hunks.Where(h => h.Class == null).Select(h => h + "\n      why: " + h.Why)) + (metaCls == null ? "\n    metadata: R " + r.Meta + "\n              C " + c.Meta : "");
                        if (Explain("method-changed", ck, c.Content(), r.Content(), "unexplained:\n    " + detail, row => row.Classes.Split('+').Contains("MANUAL") ? null : "has unexplained hunks; only class MANUAL accepts them"))
                        { explained++; foreach (var h in hunks.Where(h => h.Class != null)) Count(h.Class); }
                    }
                }
                foreach (var ck in cKeys.Where(k => !matchedC.Contains(k)).OrderBy(k => k, StringComparer.Ordinal))
                {
                    // Entries have no R counterpart. Keep the method tally scoped to compared gameplay bodies.
                    if (entries.Contains(ck)) { Count("COUNTER"); continue; }
                    foreach (var m in input.C.Methods[ck]) Explain("method-added", ck, m.Content(), null, "method added", row => StructuralRow("method-added", ck, null, row.Classes, rules));
                }
                totalUnexplained += unexplained;
                var countText = string.Join(" ", counts.Select(kv => kv.Key + "=" + kv.Value));
                res.Summary.Add("G-PARITY " + nn + " " + (alpha2 ?? folder) + ": methods=" + methods + " identical=" + identical + " explained=" + explained + " (" + countText + ") unexplained=" + unexplained);
                res.Report.Add("## " + part + " (" + (alpha2 ?? "?") + "): R-opt types " + rTypes.Count + ", build types " + cTypes.Count);
                res.Report.AddRange(lines);
            }
            foreach (var kv in rows.Where(kv => !kv.Value.Used)) res.Report.Add("unused allowlist entry: " + kv.Value.Line);
            res.Unused = rows.Values.Count(r => !r.Used);
            res.Parts = present.Count;
            res.Unexplained = totalUnexplained;
            if (input.UpdateHashes)
            {
                var outLines = new List<string>();
                foreach (var l in input.AllowlistLines)
                {
                    var c = l.TrimEnd('\r').Split('\t');
                    if (!l.StartsWith("#", StringComparison.Ordinal) && c.Length >= 6 && hashUpdates.TryGetValue(c[0] + "\t" + c[1], out var hv)) { c[2] = hv.tc; c[3] = hv.rf; outLines.Add(string.Join("\t", c)); }
                    else outLines.Add(l.TrimEnd('\r'));
                }
                res.UpdatedAllowlist = string.Join("\n", outLines);
            }
            res.Pass = res.Errors.Count == 0 && res.Unexplained == 0 && res.Unused == 0;
            res.Verdict = "G-PARITY: " + (res.Pass ? "PASS" : "FAIL") + " parts=" + res.Parts + " unexplained=" + res.Unexplained + " allowlist=" + res.Allowlist + " unused=" + res.Unused;
            // review round 4 (minor findings): a FAIL caused by list errors says so on the verdict line (PASS grammar unchanged)
            if (res.Errors.Count > 0) res.Verdict += " errors=" + res.Errors.Count;
            return res;
        }

        // Recognize only the entry for this exact TSV sub-slot and signature. The shared body still goes through normal parity.
        static bool IsCounterEntry(IlMethod method, string sharedBody, int sub, int args)
        {
            var il = method.Body;
            return method.Eh.Count == 0 && il.Count == args + 3 &&
                   Regex.IsMatch(method.Meta, @"(^|;)flags=[^;]*\bStatic\b") &&
                   Enumerable.Range(0, args).All(i => il[i].Op.StartsWith("ldarg", StringComparison.Ordinal) && IlClassify.ArgIndex(il[i]) == i) &&
                   IlParse.LdcValue(il[args]) == sub && il[args + 1].Text == "call " + sharedBody && il[args + 2].Op == "ret";
        }

        /// <summary>Review round 4 (finding "allowlist rows for structural differences accept any class label"): the class
        /// labels a structural row may carry. MANUAL (with its note) always; DROP on a removed type (checked against
        /// parts/order.tsv by the caller); PIN on a removed field that holds a 64-hex pin or belongs to a pin-type, and on a
        /// removed method that is a pin-member; PROXYV on a removed field or method of a verifier type (or a field typed as
        /// one). Any other label (or class) is refused, so a row cannot skip the DROP check by its label. M1 B2c (gap
        /// G-B2-1): GATE on a field whose type changes from an old gate type to TwinCells.Platform.FaultGate, the
        /// field-removed row (typed gate-type) and the field-added row (typed FaultGate) of the same owner and name
        /// (otherSideFieldType: the type of the field with this owner and name on the other side, or null).</summary>
        static string StructuralRow(string kind, string key, string rContent, string classes, ParityRules rules, Func<string, string> otherSideFieldType = null, ICollection<string> otherKeys = null)
        {
            var cl = classes.Split('+');
            if (cl.Contains("MANUAL")) return null;
            int c = key.IndexOf("::", StringComparison.Ordinal);
            string owner = c < 0 ? key : key.Substring(0, c);
            string member = c < 0 ? "" : key.Substring(c + 2).Split('|', ':')[0];
            string fieldType = kind == "field-removed" && c >= 0 && key.IndexOf(':', c + 2) > 0 ? key.Substring(key.IndexOf(':', c + 2) + 1) : null;
            string ownType = (kind == "field-removed" || kind == "field-added") && c >= 0 && key.IndexOf(':', c + 2) > 0 ? key.Substring(key.IndexOf(':', c + 2) + 1) : null;
            foreach (var x in cl)
            {
                bool ok = false;
                if (x == "PIN" && rules != null)
                    // M1 B5a (false reject found by the first removed pin fields, BasePin/NativePin of parts 1, 2, 14): ILTool's
                    // meta prints a string constant as `const=String:"<value>"`, which the earlier pattern `const="?<64 hex>"?`
                    // never matched; the value must be exactly 64 hex digits (the end of the value anchored)
                    ok = (kind == "field-removed" && (rules.TypeListed("pin-type", owner) || (rContent != null && Regex.IsMatch(rContent, "const=(?:String:)?(?:\"[0-9A-Fa-f]{64}\"|[0-9A-Fa-f]{64})(?:;|$)")))) ||
                         (kind == "method-removed" && rules.Has("pin-member", IlClassify.StripGenerics(owner) + "::" + member));
                else if (x == "PROXYV" && rules != null)
                    ok = (kind == "field-removed" || kind == "method-removed") && (rules.TypeListed("proxyv-type", owner) || (fieldType != null && rules.TypeListed("proxyv-type", fieldType)));
                else if (x == "GATE" && rules != null && ownType != null && otherSideFieldType != null)
                {
                    var other = otherSideFieldType(owner + "::" + member);
                    ok = kind == "field-removed" ? rules.Has("gate-type", ownType) && other == "TwinCells.Platform.FaultGate"
                                                 : ownType == "TwinCells.Platform.FaultGate" && other != null && rules.Has("gate-type", other);
                    // M1 B5b: a field whose type names an old gate type inside a generic argument (a lambda's cached delegate,
                    // Func`2<Gate,Boolean>) and the same field retyped (IlClassify.Retype) on the other side
                    if (!ok && otherKeys != null)
                        ok = kind == "field-removed" ? IlClassify.Retype(key, rules) != key && otherKeys.Contains(IlClassify.Retype(key, rules))
                                                     : otherKeys.Any(k => k != key && IlClassify.Retype(k, rules) == key);
                }
                if (!ok) return kind + " row with class " + x + ": a structural row is MANUAL (with a note), DROP for a deleted type, PIN/PROXYV for a removed pin or verifier member, or GATE for a gate field retyped FaultGate";
            }
            return null;
        }

        /// <summary>A HELPER row of parity-sigmap.tsv whose R key is a run-time Type field ("Type::Field:System.Type", no
        /// '|'): its C key is the type the typeof at that field's helper call sites must name (not a signature pair).</summary>
        static bool IsTypeBinding(string[] s) => s[1] == "HELPER" && s[2].IndexOf('|') < 0 && s[2].EndsWith(":System.Type", StringComparison.Ordinal);
        /// <summary>M1 B10a: a TARGET row of parity-sigmap.tsv whose R key is a run-time Type field ("Type::Field:System.Type",
        /// no '|'): its C key is the type the target designator's typeof must name where R looked the target up in that field
        /// (TargetConversion, BoundTargetType). Any other TARGET row stays a method pair of the signature map.</summary>
        static bool IsTargetBinding(string[] s) => s[1] == "TARGET" && s[2].IndexOf('|') < 0 && s[2].EndsWith(":System.Type", StringComparison.Ordinal);

        public const int MaxGap = 4;

        /// <summary>Review round 6 (finding "PIN+PROXYV: the greedy LCS displaces the next statement's typeof(ModEntry) into
        /// the removal hunk"): the LCS places a pure removal (or pure addition) at the first of several equal positions;
        /// when the removed run's tail equals the matched instructions right before it (or its head the ones right after
        /// it), the same edit can sit up to SlideMax instructions earlier (later), on a statement boundary. An unexplained
        /// pure removal/addition is tried at each such equivalent position (the moved instructions equal one by one,
        /// matched in one run, no branch among them, and (review round 7) a local only when the kept and the moved
        /// instruction use the same local) and kept where a class explains it. The alignment maps
        /// move with it, and the move is refused when it would change the alignment anchor of a branch target or of an
        /// exception-region boundary (so the branch and region checks of IlDiff.Diff stay valid). The candidate goes through
        /// Classify unchanged: no rule is relaxed, an edit no class explains at any placement stays unexplained.
        /// M1 B9b (gap G3-B9-1, the verifier's round-3 case rc3-fm-ds-full2): the move also changes where the branches INSIDE
        /// the other hunks anchor (BranchTargets, CheckFilePin), and before B9b the other hunks kept the classes of the earlier
        /// alignment. SRC DeathSoundPatch.cs:155-156 with the Harmony check converted to EnvironmentPins.FileMatches and the
        /// HaxeProxy check deleted: the matched suffix pairs the HaxeProxy check's `newobj; throw` with the converted check's, so
        /// the converted hunk was classified while the removed comparison's brfalse anchored inside the deletion ("jumps to
        /// another place"); the HaxeProxy removal then moved to its own statement, which puts that anchor on the FileMatches
        /// branch's target, but the stale verdict stayed. Now a candidate the classes explain is kept only after every other
        /// body hunk is classified again under the moved alignment and each hunk explained before stays explained (a move that
        /// would leave an explained hunk unexplained is refused: before B9b it kept that hunk's stale class); the classes
        /// computed under the kept alignment replace the earlier ones. Every hunk is judged by Classify under one alignment.</summary>
        const int SlideMax = 8;
        static void SlideHunks(MethodDiff d, IlMethod r, IlMethod c, ClassContext ctx)
        {
            int n = r.Body.Count, m = c.Body.Count;
            // the anchors IlDiff.Diff compared: the targets of the matched branches (a moved instruction is never a branch,
            // so which branches are matched does not change) and every exception-region boundary of both sides
            var rTargets = r.Body.Where(x => x.Targets != null && d.MapR[x.Index] >= 0).SelectMany(x => x.Targets).Concat(r.Eh.SelectMany(e => new[] { e.TryStart, e.TryEnd, e.HStart, e.HEnd })).Distinct().ToList();
            var cTargets = c.Body.Where(x => x.Targets != null && d.MapC[x.Index] >= 0).SelectMany(x => x.Targets).Concat(c.Eh.SelectMany(e => new[] { e.TryStart, e.TryEnd, e.HStart, e.HEnd })).Distinct().ToList();
            string Anchors() => string.Join(",", rTargets.Select(t => IlDiff.AnchorR(d, t, n, m))) + "|" + string.Join(",", cTargets.Select(t => IlDiff.AnchorC(d, t, m)));
            foreach (var h in d.Hunks.Where(x => x.Kind == "body" && x.Class == null && (x.Added.Count == 0) != (x.Removed.Count == 0)).ToList())
            {
                if (h.Class != null) continue;   // M1 B9b: explained under an earlier kept move
                bool removal = h.Added.Count == 0;
                var body = removal ? r.Body : c.Body; var other = removal ? c.Body : r.Body;
                var map = removal ? d.MapR : d.MapC; var back = removal ? d.MapC : d.MapR;
                int a = removal ? h.RStart : h.CStart, b = removal ? h.REnd : h.CEnd, j = removal ? h.CStart : h.RStart;
                bool Plain(IlInstr x) => x.Targets == null && x.Local < 0;
                // review round 7 (p7c, CoopPadFix.cs:55-58: the pin's `ldloc proxy` and the next statement's `ldloc proxy`):
                // a local load or store moves too when the kept and the moved instruction use the SAME local, so the matched
                // pair keeps its R->C local mapping (IlDiff.Diff's consistency check stays valid)
                bool Movable(IlInstr keep, IlInstr move, IlInstr partner) => keep.Targets == null && move.Targets == null && partner.Targets == null &&
                    ((Plain(keep) && Plain(move) && Plain(partner)) || (keep.Local >= 0 && keep.Local == move.Local));
                var before = Anchors();
                Hunk found = null;
                foreach (var up in new[] { true, false })
                {
                    for (int s = 1; s <= SlideMax && found == null; s++)
                    {
                        // the s instructions that change side: [a-s, a) and [b-s, b) (up), [b, b+s) and [a, a+s) (down)
                        if ((up ? a - s : b + s) < 0 || (up ? a - s : b + s) > body.Count || (up ? j - s < 0 : j + s > other.Count)) break;
                        bool ok = true;
                        for (int t = 1; t <= s && ok; t++)
                        {
                            int keep = up ? a - t : b + t - 1, move = up ? b - t : a + t - 1, cj = up ? j - t : j + t - 1;
                            ok = keep >= 0 && keep < body.Count && map[keep] == cj && body[keep].Text == body[move].Text && Movable(body[keep], body[move], other[cj]);
                        }
                        if (!ok) break;
                        int na = up ? a - s : a + s, nb = up ? b - s : b + s, nj = up ? j - s : j + s;
                        var cand = new Hunk { RStart = removal ? na : nj, REnd = removal ? nb : nj, CStart = removal ? nj : na, CEnd = removal ? nj : nb };
                        for (int k = na; k < nb; k++) (removal ? cand.Removed : cand.Added).Add(body[k]);
                        // move the alignment; keep it only when every anchor stays, and only when a class explains the candidate
                        var saved = new List<(int, int, int, int)>();
                        for (int t = 1; t <= s; t++)
                        {
                            int keep = up ? a - t : b + t - 1, move = up ? b - t : a + t - 1, cj = up ? j - t : j + t - 1;
                            saved.Add((keep, map[keep], move, map[move]));
                            map[keep] = -1; map[move] = cj; back[cj] = move;
                        }
                        var idx = d.Hunks.IndexOf(h);
                        bool anchorsKept = Anchors() == before;
                        if (anchorsKept)
                        {
                            d.Hunks[idx] = cand;
                            cand.Class = IlClassify.Classify(cand, ctx, out var why); cand.Why = why;
                            if (cand.Class != null)
                            {
                                // M1 B9b: every other body hunk again, under the moved alignment
                                var others = d.Hunks.Where(x => x.Kind == "body" && x != cand).ToList();
                                var was = others.Select(x => (x.Class, x.Why)).ToList();
                                foreach (var o in others) { o.Class = IlClassify.Classify(o, ctx, out var ow); o.Why = ow; }
                                if (Enumerable.Range(0, others.Count).All(k => was[k].Class == null || others[k].Class != null)) { found = cand; d.Slides++; break; }
                                for (int k = 0; k < others.Count; k++) { others[k].Class = was[k].Class; others[k].Why = was[k].Why; }
                                d.SlidesRefused++;
                            }
                            d.Hunks[idx] = h;
                        }
                        foreach (var (keep, km, move, mm) in saved) { map[keep] = km; map[move] = mm; back[km] = keep; }
                        if (!anchorsKept) break;
                    }
                    if (found != null) break;
                }
            }
        }
        /// <summary>The LCS can split one rewritten statement into several hunks around instructions both sides share
        /// (typeof's GetTypeFromHandle, a name string, ldarg.0). Two neighbouring hunks that are both unexplained are
        /// tried together when at most MaxGap shared instructions lie between them (they appear on both sides of the
        /// merged hunk); the merge is kept only when a class explains it. An explained hunk absorbs only a neighbour of
        /// neutral instructions, and only when the merge keeps its class (B1 fix: the null target of a removed
        /// AddEventHandler that the LCS split off its call). The merged hunk goes through every structural rule as a whole
        /// (review finding A10), so a changed constant in one fragment is not owned by the class of another: it must be an
        /// argument of an owned instruction of its side or stand unchanged on the other side.</summary>
        static void Coalesce(MethodDiff d, IlMethod r, IlMethod c, ClassContext ctx)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                var body = d.Hunks.Where(h => h.Kind == "body").OrderBy(h => h.CStart).ThenBy(h => h.RStart).ToList();
                for (int i = 0; i + 1 < body.Count && !changed; i++)
                {
                    Hunk a = body[i], b = body[i + 1];
                    // two unexplained hunks; or (B1 fix) an explained hunk and a neighbour of neutral instructions only,
                    // kept only when the merge gets the explained hunk's class (an argument the LCS split off, such as
                    // the null target of a removed AddEventHandler)
                    bool aNeutral = a.Class == null && a.Removed.Concat(a.Added).All(IlClassify.IsNeutral);
                    bool bNeutral = b.Class == null && b.Removed.Concat(b.Added).All(IlClassify.IsNeutral);
                    if (a.Class != null && b.Class != null) continue;
                    if ((a.Class != null && !bNeutral) || (b.Class != null && !aNeutral)) continue;
                    int gr = b.RStart - a.REnd, gc = b.CStart - a.CEnd;
                    if (gr != gc || gr < 0 || gr > MaxGap) continue;
                    var m = new Hunk { RStart = a.RStart, REnd = b.REnd, CStart = a.CStart, CEnd = b.CEnd };
                    for (int k = a.RStart; k < b.REnd; k++) m.Removed.Add(r.Body[k]);
                    for (int k = a.CStart; k < b.CEnd; k++) m.Added.Add(c.Body[k]);
                    m.Class = IlClassify.Classify(m, ctx, out var why); m.Why = why;
                    if (m.Class == null) continue;
                    var kept = a.Class ?? b.Class;
                    if (kept != null && m.Class != kept) continue;
                    int at = d.Hunks.IndexOf(a);
                    d.Hunks.Remove(a); d.Hunks.Remove(b); d.Hunks.Insert(at, m);
                    changed = true;
                }
            }
        }

        /// <summary>The ModuleId argument: an added hunk of one ldc.i4 whose value is the first argument of a static call
        /// into TwinCells.Platform (HookHub.Patch, ModuleHost.Present, ...) or of a HELPER call, found by the stack walk,
        /// takes the class of the hunk that holds that call (HELPER for a helper call that both sides share). With a
        /// ModuleIdValue the constant must equal the part's ModuleId.</summary>
        static void ArgConstants(MethodDiff d, IlMethod c, ClassContext ctx)
        {
            foreach (var h in d.Hunks.Where(h => h.Kind == "body" && h.Class == null && h.Removed.Count == 0 && h.Added.Count == 1 && IlParse.LdcValue(h.Added[0]).HasValue).ToList())
            {
                // review round 4 (finding "G-PARITY FAILs the dominant install shape": the backward walk counted no receiver
                // for `call System.Type::GetMethod` on a typeof): the stack flow finds the call that takes the constant
                int k = ModuleIdCall(c, ctx, h.CStart);
                if (k < 0) continue;
                var x = c.Body[k];
                bool helper = ctx.HelperKeys.Contains(x.Operand);
                // own-module calls take the part's id here; for ModuleHost.Present/TypeIfPresent/TypeAnyState the
                // owner hunk's ModuleIdArguments checked the value against the names it replaces (review round 2)
                if (!IlClassify.IsOtherModuleCall(x, ctx) && ctx.ModuleIdValue > 0 && IlParse.LdcValue(h.Added[0]) != ctx.ModuleIdValue) continue;
                var owner = d.Hunks.FirstOrDefault(o => o.Kind == "body" && o.Class != null && o.CStart <= k && k < o.CEnd);
                var cls = owner?.Class ?? (helper ? "HELPER" : null);
                if (cls != null) { h.Class = cls; h.Why = null; }
            }
        }

        /// <summary>The call that takes the constant at C index j as its first (ModuleId) argument: a static call into
        /// TwinCells.Platform or a HELPER call whose first parameter is a ModuleId, found by the stack flow; -1 otherwise.</summary>
        static int ModuleIdCall(IlMethod c, ClassContext ctx, int j)
        {
            var flow = ctx.CFlow;
            if (flow == null || !flow.Ok || j < 0 || j >= flow.Consumers.Length || flow.Consumers[j].Count != 1) return -1;
            int k = flow.Consumers[j].First();
            var x = c.Body[k];
            if (x.Op != "call" || !(x.Operand.StartsWith("TwinCells.Platform.", StringComparison.Ordinal) || ctx.HelperKeys.Contains(x.Operand))) return -1;
            var ps = IlParse.ParamTypes(x.Operand);
            if (ps.Count == 0 || ps[0] != "TwinCells.Platform.ModuleId" || flow.Popped[k].Count != ps.Count) return -1;
            var first = flow.Popped[k][0];
            return first.Count == 1 && first.First() == j ? k : -1;
        }

        /// <summary>Review round 4 (finding "two consecutive installs": the next statement's ModuleId constant lands at the
        /// end of the previous install's hunk): an added ModuleId constant at either end of a body hunk whose call lies
        /// outside that hunk is split off into a hunk of its own (ArgConstants then gives it its call's class).</summary>
        static void SplitModuleIds(MethodDiff d, IlMethod c, ClassContext ctx)
        {
            SplitEntryCounter(d, c);
            foreach (var h in d.Hunks.Where(h => h.Kind == "body" && h.Added.Count >= 2).ToList())
            {
                bool Outside(int k) => k < h.CStart || k >= h.CEnd;
                var last = h.Added[h.Added.Count - 1];
                if (IlParse.LdcValue(last).HasValue) { int k = ModuleIdCall(c, ctx, last.Index); if (k >= 0 && Outside(k))
                {
                    h.Added.RemoveAt(h.Added.Count - 1); h.CEnd--;
                    d.Hunks.Insert(d.Hunks.IndexOf(h) + 1, new Hunk { RStart = h.REnd, REnd = h.REnd, CStart = last.Index, CEnd = last.Index + 1, Added = { last } });
                } }
                if (h.Added.Count == 0) continue;
                var first = h.Added[0];
                if (IlParse.LdcValue(first).HasValue && h.Added.Count + h.Removed.Count > 1) { int k = ModuleIdCall(c, ctx, first.Index); if (k >= 0 && Outside(k))
                {
                    h.Added.RemoveAt(0); h.CStart++;
                    d.Hunks.Insert(d.Hunks.IndexOf(h), new Hunk { RStart = h.RStart, REnd = h.RStart, CStart = first.Index, CEnd = first.Index + 1, Added = { first } });
                } }
                if (h.Added.Count == 0 && h.Removed.Count == 0) d.Hunks.Remove(h);
            }
        }

        /// <summary>M1 B5a (false reject found by the first counted part methods with a breadcrumb: CorpseRotationPatch.AfterPin,
        /// DeadCameraPatch.SelectTarget, ReviveDamageBoundary.Invoke): the build's counter statement and the part's first
        /// statement (a breadcrumb mark) are both new at the method entry, so the LCS gives them one hunk, which no single
        /// class owns. A body hunk at C index 0 that starts with the exact counter statement (`ldc.i4 &lt;slot&gt;; call
        /// PatchCounters::Hit(Int32)`, or the multi-target form with `ldarg &lt;__tcCounterSub&gt;`) and holds more is split
        /// after it: the counter becomes a hunk of its own (COUNTER checks it at the method entry) and the rest is classified
        /// alone. Splitting never relaxes a rule: both pieces must be explained.</summary>
        static void SplitEntryCounter(MethodDiff d, IlMethod c)
        {
            var h = d.Hunks.FirstOrDefault(x => x.Kind == "body" && x.CStart == 0 && x.Added.Count >= 3);
            if (h == null) return;
            int k = 0;
            if (h.Added[0].Text == "ldc.i4 <slot>" && h.Added[1].Text == IlParse.HitPrefix + ")") k = 2;
            else if (h.Added.Count >= 4 && h.Added[0].Text == "ldc.i4 <slot>" && h.Added[1].Op.StartsWith("ldarg", StringComparison.Ordinal) &&
                     h.Added[2].Text == IlParse.HitPrefix + ",Int32)") k = 3;
            if (k == 0 || h.Added.Count + h.Removed.Count <= k) return;
            var counter = new Hunk { RStart = h.RStart, REnd = h.RStart, CStart = h.CStart, CEnd = h.CStart + k };
            counter.Added.AddRange(h.Added.Take(k));
            h.Added.RemoveRange(0, k);
            h.CStart += k;
            d.Hunks.Insert(d.Hunks.IndexOf(h), counter);
        }

        /// <summary>Review round 4 (findings "the D-M1-17 TypeIfPresent form fails", "G-PARITY FAILs the dominant install
        /// shapes"): the LCS splits the arguments of a converted call into hunks of their own around the instructions both
        /// sides share (a part-name string that became a ModuleId, a HarmonyMethod that became a patch designator, a GetEvent
        /// that became HookHub.Event). Such a hunk takes the class of the conversion pair whose arguments it holds: an R call
        /// and its C replacement explained in one HOOK, TRANSITIONAL or FIND hunk, whose class check compared those
        /// arguments position by position (InstallArguments, Pairs). Review round 5: every removed instruction must be in the
        /// R instructions that pair's check compared, every added one in the C instructions it compared (IlClassify.Compared:
        /// a same-expression argument, a verified designator conversion, PatchSpecs' HarmonyMethod with its initializer, the
        /// role values of a lookup pair, the guarded typeof), and the hunk must pass NeutralRule and BranchTargets on its own
        /// (round 4 took the whole argument expression and let a changed constant ride along).</summary>
        static void ArgumentHunks(MethodDiff d, ClassContext ctx) => ArgumentHunksImpl(d, ctx);

        /// <summary>Review round 4: the LCS can end a hunk with the first arguments of the NEXT converted call (two lookups or
        /// installs in one statement: `FindType(a, b), FindType(c, d)` -> the second call's part name and ModuleId sit at
        /// the end of the first call's hunk). The longest suffix of a hunk side whose values are consumed only by instructions
        /// of later body hunks (or of that suffix) is split off into a hunk of its own, so each piece is classified alone
        /// (ArgumentHunks then gives it the class of the call whose arguments it holds). Splitting never relaxes a rule:
        /// both pieces must be explained.</summary>
        static void SplitTrailingArgs(MethodDiff d, IlMethod r, IlMethod c, ClassContext ctx)
        {
            if (ctx.RFlow == null || ctx.CFlow == null || !ctx.RFlow.Ok || !ctx.CFlow.Ok) return;
            foreach (var h in d.Hunks.Where(x => x.Kind == "body").ToList())
            {
                var laterR = new HashSet<int>(d.Hunks.Where(o => o.Kind == "body" && o != h && o.RStart >= h.REnd).SelectMany(o => o.Removed.Select(x => x.Index)));
                var laterC = new HashSet<int>(d.Hunks.Where(o => o.Kind == "body" && o != h && o.CStart >= h.CEnd).SelectMany(o => o.Added.Select(x => x.Index)));
                int Suffix(List<IlInstr> side, StackFlow flow, HashSet<int> later)
                {
                    var taken = new HashSet<int>(); int n = 0;
                    for (int i = side.Count - 1; i >= 0; i--)
                    {
                        var cons = flow.Consumers[side[i].Index];
                        if (cons.Count == 0 || !cons.All(k => later.Contains(k) || taken.Contains(k))) break;
                        taken.Add(side[i].Index); n++;
                    }
                    return n;
                }
                int rs = Suffix(h.Removed, ctx.RFlow, laterR), cs = Suffix(h.Added, ctx.CFlow, laterC);
                if (rs + cs == 0 || (h.Removed.Count - rs) + (h.Added.Count - cs) == 0) continue;
                var tail = new Hunk { RStart = h.REnd - rs, REnd = h.REnd, CStart = h.CEnd - cs, CEnd = h.CEnd };
                tail.Removed.AddRange(h.Removed.Skip(h.Removed.Count - rs)); tail.Added.AddRange(h.Added.Skip(h.Added.Count - cs));
                h.Removed.RemoveRange(h.Removed.Count - rs, rs); h.Added.RemoveRange(h.Added.Count - cs, cs);
                h.REnd -= rs; h.CEnd -= cs;
                d.Hunks.Insert(d.Hunks.IndexOf(h) + 1, tail);
            }
        }

        static void ArgumentHunksImpl(MethodDiff d, ClassContext ctx)
        {
            if (ctx?.Rules == null || ctx.RFlow == null || ctx.CFlow == null || !ctx.RFlow.Ok || !ctx.CFlow.Ok) return;
            // review round 5 (finding "HOOK: changed constants inside a computed install argument are explained again"): a pair
            // contributes only the instructions its owner check actually compared (IlClassify.InstallPairCompared for HOOK,
            // IlClassify.PairCompared for TRANSITIONAL and FIND: the role values, and the guarded typeof of the "typed +
            // Present" form), not the whole argument expression (round 4's ExtendedTree let a changed BindingFlags or
            // priority constant ride along)
            var pairs = new List<(HashSet<int> R, HashSet<int> C, string Cls)>();
            foreach (var e in d.Hunks.Where(x => x.Kind == "body" && x.Class != null && x.Removed.Count > 0 && x.Added.Count > 0))
            {
                var classes = e.Class.Split('+');
                if (classes.Contains("HOOK"))
                    foreach (var kind in new[] { "patch", "unpatch", "add", "remove" })
                    {
                        var rem = e.Removed.Where(x => IlClassify.InstallKindOf(x, ctx) == kind).ToList(); var add = e.Added.Where(x => IlClassify.InstallKindOf(x, ctx) == kind).ToList();
                        for (int k = 0; k < Math.Min(rem.Count, add.Count); k++)
                        {
                            var cmp = IlClassify.InstallPairCompared(rem[k], add[k], ctx);
                            if (cmp != null) pairs.Add((cmp.R, cmp.C, "HOOK"));
                        }
                    }
                foreach (var (cls, rule) in new[] { ("TRANSITIONAL", "transitional-pair"), ("FIND", "find-pair") })
                {
                    if (!classes.Contains(cls)) continue;
                    foreach (var cmp in IlClassify.PairCompared(e, ctx, rule)) pairs.Add((cmp.R, cmp.C, cls));
                }
                // review round 6: a standalone TARGET lookup/designator pair (TargetConversion compared its arguments)
                if (classes.Contains("TARGET"))
                    foreach (var cmp in IlClassify.TargetCompared(e, ctx)) pairs.Add((cmp.R, cmp.C, "TARGET"));
            }
            if (pairs.Count == 0) return;
            foreach (var h in d.Hunks.Where(x => x.Kind == "body" && x.Class == null && x.Removed.Count + x.Added.Count > 0))
            {
                foreach (var p in pairs)
                {
                    if (!h.Removed.All(x => p.R.Contains(x.Index)) || !h.Added.All(x => p.C.Contains(x.Index))) continue;
                    // and the hunk passes the structural rules on its own: its neutral instructions feed the compared
                    // expression (or pair with the other side), and its branches stay where they were
                    var rule = IlClassify.Rule(p.Cls);
                    var w = IlClassify.NeutralRule(h, ctx, new[] { rule }, p.R, p.C) ?? IlClassify.BranchTargets(h, ctx);
                    if (w != null) { h.Why = "argument hunk of a " + p.Cls + " pair: " + w; continue; }
                    h.Class = p.Cls; h.Why = null;
                    break;
                }
            }
        }
        static HashSet<int> ArgTreeOf(StackFlow flow, IList<IlInstr> body, HashSet<int> producers)
        {
            if (producers == null || producers.Count == 0 || producers.Any(p => p < 0)) return null;
            var seen = new HashSet<int>(); var todo = new Stack<int>(producers);
            foreach (var p in producers) seen.Add(p);
            while (todo.Count > 0)
                foreach (var set in flow.Popped[todo.Pop()]) foreach (var p in set) { if (p < 0) return null; if (seen.Add(p)) todo.Push(p); }
            return seen;
        }

        static IlMethod Remap(IlMethod m, IDictionary<string, string> map)
        {
            if (map.Count == 0) return m;
            var x = new IlMethod { Key = m.Key, Type = m.Type, Name = m.Name, Sig = m.Sig, NoBody = m.NoBody, Meta = m.Meta, Eh = m.Eh };
            foreach (var i in m.Body)
            {
                // M1 B5a (false reject found by the first ported parts with locals in an install's arguments): the local
                // index is copied too; without it every remapped R method lost its locals (Local = -1), so the R->C local
                // mapping was empty and a local Harmony instance or target was "another expression" (SameArgument, Canon)
                var n = new IlInstr { Index = i.Index, Offset = i.Offset, Op = i.Op, Operand = i.Operand, Text = i.Text, Targets = i.Targets, Local = i.Local };
                if (i.Targets == null && map.TryGetValue(i.Operand, out var to)) { n.Operand = to; n.Text = i.Op + " " + to; }
                x.Body.Add(n);
            }
            return x;
        }

        /// <summary>Review round 6: a method of an ENTRY type (ClassContext.EntryTypes) that an entry-override row of
        /// parity-rules.tsv names ("Initialize|Void()"), compared without a signature mapping.</summary>
        static bool EntryOverride(IlMethod r, string mapping, ClassContext ctx)
        {
            if (mapping != null || ctx?.Rules == null || r?.Key == null) return false;
            int at = r.Key.IndexOf("::", StringComparison.Ordinal);
            return at > 0 && ctx.EntryTypes.Contains(IlSide.TypeOfKey(r.Key)) && ctx.Rules.Has("entry-override", r.Key.Substring(at + 2));
        }

        /// <summary>identical | explained | unexplained, with the hunks (each classified) and the metadata class.</summary>
        public static string CompareMethod(IlMethod r, IlMethod c, string mapping, ClassContext ctx, out List<Hunk> hunks, out string metaCls)
        {
            hunks = new List<Hunk>();
            if (r.NoBody != c.NoBody)
            {
                hunks.Add(new Hunk { Kind = "body-presence", Why = "one side has no body" });
                metaCls = IlClassify.ClassifyMeta(r.Meta, c.Meta, mapping, EntryOverride(r, mapping, ctx), out _);
                return "unexplained";
            }
            var d = IlDiff.Diff(r, c);
            ctx.R = r; ctx.C = c; ctx.Diff = d;
            ctx.RFlow = d.Hunks.Count > 0 ? StackFlow.Of(r, ctx.StaticOf, ctx.InstanceCalls) : null;
            ctx.CFlow = d.Hunks.Count > 0 ? StackFlow.Of(c, ctx.StaticOf, ctx.InstanceCalls) : null;
            SplitModuleIds(d, c, ctx);
            SplitTrailingArgs(d, r, c, ctx);
            foreach (var h in d.Hunks.Where(h => h.Kind == "body")) { h.Class = IlClassify.Classify(h, ctx, out var why); h.Why = why; }
            SlideHunks(d, r, c, ctx);
            Coalesce(d, r, c, ctx);
            ArgConstants(d, c, ctx);
            ArgumentHunks(d, ctx);
            foreach (var h in d.Hunks.Where(h => h.Kind != "body")) { h.Class = IlClassify.Classify(h, ctx, out var why); h.Why = why; }
            hunks = d.Hunks;
            metaCls = IlClassify.ClassifyMeta(r.Meta, c.Meta, mapping, EntryOverride(r, mapping, ctx), out var derived);
            bool bodyOk = hunks.All(h => h.Class != null);
            if (metaCls != null && derived && (hunks.Count == 0 || !bodyOk)) metaCls = null;   // derived metadata needs explained body hunks
            // review round 3: and the locals and initlocals change only as the explained hunks make them change
            if (metaCls != null && derived && bodyOk)
            {
                var why = IlClassify.DerivedLocals(r, c, ctx, hunks);
                if (why != null) { metaCls = null; hunks.Add(new Hunk { Kind = "derived", Why = why }); }
            }
            if (hunks.Count == 0 && metaCls == "same") return "identical";
            return bodyOk && metaCls != null ? "explained" : "unexplained";
        }
    }
}
