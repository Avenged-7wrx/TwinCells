// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G-PATCH, build half, the DLL side (migration design section 3 row G-PATCH (build half), 1.4, 1.8 item 3, section 6;
// decisions D-M1-03, D-M1-22, D-M1-23, D-M1-24; batch M1 B3c). build/gates/G-PATCH.ps1 hands it the build output and the
// committed build data; it reads TwinCells.dll, the worker DLL (from B4) and the pinned DCCM refs (RefDir: GameProxy.dll
// and the DCCM host DLLs) with System.Reflection.Metadata only (nothing is loaded for execution). The parts pass inside
// build.ps1 is the first half (extraction, D-M1-23, counters, slots); this side checks what the build produced against
// the binaries the parts run on:
//   build-data       the committed patch-targets.txt / patch-methods.tsv are the data this build extracted (build.json),
//                    and TwinCells.dll embeds build/transpilers.tsv and the patch-methods rows ModuleHost reads at start-up
//   row              every row of patch-targets.txt, patch-methods.tsv, transpilers.tsv, subfeatures.tsv,
//                    not-installed.tsv, legacy-pins.tsv, dccm-targets.txt and manual-targets.tsv has its form; parts are
//                    the module folders of TwinCells.Platform.ModuleId (read from the DLL)
//   target           every target resolves to exactly one member with HookHub's rules, any access, declared only: typed
//                    "T::M(p,..)" by its exact parameter keys, "T::M()" the parameterless overload (gap G-B3-9: HookHub's
//                    typeof(void)), "T::M(*)" a name-only lookup that must be unique, ".ctor" the instance constructors,
//                    "T::prefix*" one compiler-made method (Nested), "event:T::E" one declared event; types are looked up
//                    in TwinCells.dll, the worker, GameProxy.dll and the DCCM refs (the first that defines the type)
//   dccm             every "dccm:T::M(sig)" target of an install has a target row of its part in dccm-targets.txt; every
//                    row of dccm-targets.txt resolves in the pinned DCCM assemblies in HookHub.Dccm's order (target rows:
//                    the member with exactly that signature key; bind rows: one declared field, method or property of
//                    that name, or, M1 B6a, "T::M(sig)" one method with exactly that signature key), and a target row of a
//                    built part is used by an install
//   dccm-bind        M1 B11b (gap G6-B7-2, G3-P-3): every by-name lookup string of a built part's IL (LookupScan: an ldstr
//                    whose first following call is a System.Type member lookup or a part helper that forwards an argument to
//                    one, or an ldstr compared with MemberInfo.Name; a lookup on typeof(T) of a non-DCCM T skipped) that names a
//                    field, method or property declared by a DCCM type (delegate and compiler-made types and the delegate
//                    method names Invoke/BeginInvoke/EndInvoke left out) has a bind or target row of its part naming a member
//                    of that name, or a reviewed name row (part, method, string); a name row of a built part that matches no
//                    such lookup, or one beside a bind row of that name, fails. By name: the IL does not say which type a
//                    Type value holds (info line "dccm lookups: ..."; the verdict line is unchanged). Accepted residual (M1 B11
//                    fixes round 1, verifier evasion seeds s10b and s12, recorded, not chased): a Name compare counts only in
//                    the form get_Name; ldstr; String.op_Equality/Equals, so the reversed operands ("X" == m.Name) and an
//                    Equals/Compare overload with a StringComparison argument are no lookup; no part uses either form on a DCCM name
//   name-only        gap G-B3-9, the DLL half: every HookHub.Method / HookHub.Ctor call in a part type whose arguments are
//                    a constant type, a constant name (Method) and an empty Type[] is a name-only lookup; its name must be
//                    unique among the type's declared methods (constructors) of any access in the real metadata (the
//                    compiler sees only the public members of a referenced assembly)
//   direct           no part type calls HarmonyLib.Harmony Patch/Unpatch*/PatchAll*/ReversePatch/CreateReversePatcher,
//                    EventInfo.AddEventHandler/RemoveEventHandler or an add_/remove_ accessor of a Hook_ type
//   report           no part type keeps the slot-less HookHub.Matched(int) (the parts pass rewrites it)
//   counter          every counted install (prefix, postfix, finalizer, native probe) has its patch-methods row (part,
//                    method, kind - "probe" for a native hook - and target, as the parts pass writes them); a transpiler
//                    install has none of its own (M1 B3 fixes round 2: D-M1-03 counts only its build/transpilers.tsv
//                    helpers, kind "helper"; CounterRowKind is the one rule, PartsPassTests checks the parts pass against
//                    it); every row's method is a counter-row method of an install or a transpiler helper; slots are 1..n, one method
//                    each; a method on two or more Harmony targets has a direct row (sub 0) and positive subs, any other
//                    subs '-'; the method of each slot is one method of TwinCells.dll whose IL starts with the slot's
//                    PatchCounters.Hit(slot) or Hit(slot, sub) supplied by a generated entry for each multi-target row (D-M1-03)
//   subfeature       every counted method of an install has exactly one subfeatures.tsv row of its part; every row of a
//                    built part names one
//   transpiler       transpilers.tsv as TranspilerRow reads it (slots 1..n, one positive count, reported|selfAsserted,
//                    selfAsserted only for part 18); every transpiler install of a built part has its row (part,
//                    transpiler, target) and every row of a built part an install; at M1 exit 22 rows, 14 reported,
//                    8 selfAsserted (D-M1-24)
//   not-installed    each row's reason is env:<VAR>=<v>, role:host|role:client, process:worker or physical-pad, and its
//                    target is an install target of its part when the part is built; M1 B4a: a process:worker row is part
//                    18's, names the key of a worker-process row of build/worker-targets.tsv, and each such key has one;
//                    M1 B12a (gap G7-B12-2): physical-pad is the reason of RequiredPhysicalPad's targets only (part 27's two
//                    pad hooks), and a built part 27 has exactly one physical-pad row for each
//   legacy-pin       each row's member is one method of TwinCells.dll whose body hash (below) equals the row; a twin row
//                    also equals its twin's body; changed=<n> counts the mismatches. M1 B6 fixes round 1: a twin row's twin
//                    is another member, and a built part of RequiredTwins (part 13) has a twin row naming the two install
//                    targets of its patch method (the run-time twin check of SRC that moved to the build). M1 B11 fixes round 1:
//                    a built part of RequiredPins (part 20: SRC's 41 pinned bodies, CSF's MatchTrackedNativeLevel, the risk-10
//                    closure; M1 B12a, gaps G7-B12-1 and G11-B12-8: the relied-on rows of parts 21, 22, 24, 28, 29 and 30) has
//                    exactly one row of each listed kind and member
//   rewrite-target   M1 B12a (B12-pre review): every "no patch" row of docs/rewrite-targets.tsv (a plan correction: the
//                    rewrite touches a method no M1 patch sits on) names exactly one member with the target rules above,
//                    so a stale or misspelt key cannot pass as a correction; with -M1Exit the file must exist and (M1 B12b,
//                    gap G12-B12b-3) hold at least one "no patch" row
//   not-installed    M1 B12b (gaps G12-B12b-1, -2, -4): the reason no-row-yet (a "must still fire" patch whose counter no P1 row
//                    advances; like physical-pad it excuses a zero counter, never a missing install) is accepted; an env:<VAR>=<v>
//                    reason must name a switch of docs/switches.md (SwitchNames; required with -M1Exit)
//   map              M1 B12b (migration design section 6, last paragraph): docs/patch-target-map.tsv equals a fresh generation by
//                    build/gen-patch-target-map.ps1 from the same repository data, docs/p1-counters.tsv and docs/r-evidence.tsv
//                    (G-PATCH.ps1 runs the generator and hands both texts in); with -M1Exit the map must exist
//   manual           each manual-targets.tsv row (part, target) is an install of its part and resolves
//   worker           M1 B4a (gap G3-P-1): build/worker-targets.tsv, the 17 string targets of the Steam worker, each resolved
//                    in TwinCells.dll with the worker's own lookup rules to its key column, its patch methods in the worker
//                    DLL, its transpiler rows tied to the selfAsserted rows of transpilers.tsv (each named once) with their
//                    site counts in TwinCells.dll's IL, and the worker's own install sites (IL) equal to the rows in order;
//                    the file and the worker DLL exist together (CheckWorker, below)
//   worker-sites     the site count of a worker transpiler row in its TwinCells.dll target differs from its slot's count
//   worker-site      the worker's IL installs another target, kind, patch method or order than build/worker-targets.tsv
//   not-built        with -M1Exit every module folder must be built (type-origin.tsv)
// Body hash of a legacy pin: SHA-256 (hex) of the method's IL as text, operands by name (as ILTool.Disasm names them),
// branch targets and exception regions as instruction indices, after dropping a leading PatchCounters.Hit statement
// (COUNTER); JITP changes only impl flags, which are not hashed. Token- and offset-independent. G-PATCH.ps1 -PinHash prints
// it for a member, so a batch that adds a row writes the value this gate checks.
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TwinCells.Gates
{
    public sealed class GPatchInput
    {
        public string Dll = string.Empty;
        public string? WorkerDll;
        public string RefDir = string.Empty;
        public string[] TypeOrigin = Array.Empty<string>();
        public string[] PatchTargets = Array.Empty<string>();
        public string[] PatchMethods = Array.Empty<string>();
        public string[] Transpilers = Array.Empty<string>();
        public string[] Subfeatures = Array.Empty<string>();
        public string[] NotInstalled = Array.Empty<string>();
        public string[] LegacyPins = Array.Empty<string>();
        public string[] DccmTargets = Array.Empty<string>();
        public string[]? ManualTargets;
        public string[]? WorkerTargets;
        /// <summary>M1 B12a: docs/rewrite-targets.tsv (null when the repository has none, e.g. a seeded copy of build/ only).</summary>
        public string[]? RewriteTargets;
        /// <summary>M1 B12b: the switch names of docs/switches.md (null when the repository has none).</summary>
        public HashSet<string>? SwitchNames;
        /// <summary>M1 B12b: docs/patch-target-map.tsv as committed (null when absent) and a fresh generation of it (null with
        /// MapFreshError when the generator could not make one); MapInputs names what the generation read.</summary>
        public string[]? MapCommitted, MapFresh;
        public string? MapFreshError, MapInputs;
        /// <summary>build.json partsPass.patchTargetsSha256 / patchMethodsSha256 (null when the build has none).</summary>
        public string? BuildPatchTargetsSha;
        public string? BuildPatchMethodsSha;
        public bool M1Exit;
    }

    public sealed class GPatchResult
    {
        public readonly List<string> Violations = new List<string>();
        public readonly List<string> Info = new List<string>();
        public readonly SortedDictionary<string, int> Kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        public int Targets, Typed, Dccm, Worker, PatchMethods, Slots, SubSlots, Transpilers, Reported, SelfAsserted, NonConstant, Direct, LegacyPins, Changed, NotBuilt, NameOnly;
        /// <summary>M1 B11b (gap G6-B7-2): by-name lookup strings of built parts that name a DCCM member, those covered by a
        /// bind or target row of their part, those covered by a reviewed name row (an info line; the verdict line is unchanged).</summary>
        public int DccmLookups, DccmBound, DccmNamed;
        public bool Pass => Violations.Count == 0;

        public string Verdict =>
            "G-PATCH (build): targets=" + Targets + " typed=" + Typed + " dccm=" + Dccm + " worker=" + Worker + " patchMethods=" + PatchMethods + " slots=" + Slots +
            " subSlots=" + SubSlots + " transpilers=" + Transpilers + " reported=" + Reported + " selfAsserted=" + SelfAsserted + " nonConstant=" + NonConstant +
            " direct=" + Direct + " legacyPins=" + LegacyPins + " changed=" + Changed + " notBuilt=" + NotBuilt + " nameOnly=" + NameOnly +
            (Pass ? " PASS" : " FAIL violations=" + Violations.Count + " " + string.Join(" ", Kinds.Select(k => k.Key + "=" + k.Value)));

        internal void Fail(string kind, string where, string what)
        {
            Violations.Add(kind + "\t" + where + "\t" + what);
            Kinds.TryGetValue(kind, out int n);
            Kinds[kind] = n + 1;
        }
    }

    /// <summary>One assembly's metadata (kept open for the run).</summary>
    internal sealed class Meta : IDisposable
    {
        public readonly string Path;
        public readonly string Name;
        private readonly FileStream _fs;
        public readonly PEReader Pe;
        public readonly MetadataReader R;
        public readonly Dictionary<string, TypeDefinitionHandle> Types = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
        public readonly KeySig Sig;

        public Meta(string path)
        {
            Path = path;
            _fs = File.OpenRead(path);
            Pe = new PEReader(_fs);
            R = Pe.GetMetadataReader();
            Name = R.IsAssembly ? R.GetString(R.GetAssemblyDefinition().Name) : System.IO.Path.GetFileNameWithoutExtension(path);
            Sig = new KeySig();
            foreach (var h in R.TypeDefinitions)
                Types[KeySig.DefName(R, h)] = h;
        }

        public void Dispose()
        {
            Pe.Dispose();
            _fs.Dispose();
        }
    }

    /// <summary>HookHub.TypeKey spelled from metadata (src/Platform/HookHub.Keys.cs; the parts pass's keys).</summary>
    internal sealed class KeySig : ISignatureTypeProvider<string, object?>
    {
        public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
        public string GetByReferenceType(string e) => e + "&";
        public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
        public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
        public string GetGenericMethodParameter(object? c, int i) => "!!" + i.ToString(CultureInfo.InvariantCulture);
        // M1 B6b (part 12's closed generic target): with the type arguments of a constructed type key as the generic context,
        // a type parameter of that type is spelled as its argument (HookHub.TypeKey of the instantiated parameter type)
        public string GetGenericTypeParameter(object? c, int i) => c is string[] a && i < a.Length ? a[i] : "!" + i.ToString(CultureInfo.InvariantCulture);
        public string GetModifiedType(string m, string u, bool r) => u;
        public string GetPinnedType(string e) => e;
        public string GetPointerType(string e) => e + "*";
        public string GetPrimitiveType(PrimitiveTypeCode t) => "System." + t.ToString();
        public string GetSZArrayType(string e) => e + "[]";
        public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => DefName(r, h);
        public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => RefName(r, h);
        public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);

        public static string DefName(MetadataReader r, TypeDefinitionHandle h)
        {
            var t = r.GetTypeDefinition(h);
            var dt = t.GetDeclaringType();
            if (!dt.IsNil)
                return DefName(r, dt) + "/" + r.GetString(t.Name);
            var ns = r.GetString(t.Namespace);
            return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
        }

        public static string RefName(MetadataReader r, TypeReferenceHandle h)
        {
            var t = r.GetTypeReference(h);
            if (t.ResolutionScope.Kind == HandleKind.TypeReference)
                return RefName(r, (TypeReferenceHandle)t.ResolutionScope) + "/" + r.GetString(t.Name);
            var ns = r.GetString(t.Namespace);
            return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
        }
    }

    /// <summary>ILTool's signature spelling (build/gates/ILTool.cs ILToolSig without modifiers: primitives by their short
    /// name, "Void(Int32)"), so legacy-pins.tsv members read like G-IL's member keys.</summary>
    internal sealed class IlNameSig : ISignatureTypeProvider<string, object?>
    {
        public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
        public string GetByReferenceType(string e) => e + "&";
        public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
        public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
        public string GetGenericMethodParameter(object? c, int i) => "!!" + i.ToString(CultureInfo.InvariantCulture);
        public string GetGenericTypeParameter(object? c, int i) => "!" + i.ToString(CultureInfo.InvariantCulture);
        public string GetModifiedType(string m, string u, bool r) => u;
        public string GetPinnedType(string e) => e + " pinned";
        public string GetPointerType(string e) => e + "*";
        public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString();
        public string GetSZArrayType(string e) => e + "[]";
        public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => KeySig.DefName(r, h);
        public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => KeySig.RefName(r, h);
        public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);
    }

    public static class GPatch
    {
        /// <summary>HookHub.Dccm's assembly order (src/Platform/HookHub.cs DccmAssemblies).</summary>
        public static readonly string[] DccmAssemblies = { "ModCore", "ModCore.Common", "ModCore.Native", "HaxeProxy", "HashlinkSharp", "HashlinkNET.Bytecode", "HashlinkNET.Compiler" };

        static readonly string[] InstallKinds = { "prefix", "postfix", "finalizer", "transpiler", "native", "reverse" };
        static readonly string[] CountedKinds = { "prefix", "postfix", "finalizer", "transpiler", "native" };

        /// <summary>M1 B3 fixes round 2: the build/patch-methods.tsv kind of the counter row that an install of
        /// <paramref name="kind"/> (a patch-targets.txt kind) has, as the parts pass writes it (PartsPass EvalInstall, Row.Counted;
        /// PlanCounters): a prefix, postfix or finalizer its own kind, a native hook "probe"; null for a transpiler (D-M1-03:
        /// only its build/transpilers.tsv helpers are counted, kind "helper") and for every other kind (reverse).
        /// PartsPassTests.TestPatchDataRowsAlignForGPatch checks the parts pass's rows against this rule.</summary>
        internal static string? CounterRowKind(string kind) => kind switch
        {
            "prefix" or "postfix" or "finalizer" => kind,
            "native" => "probe",
            _ => null,
        };

        static readonly Regex MethodKeyRx = new Regex("^[^\\s:]+::[^\\s:]+$", RegexOptions.CultureInvariant);
        // M1 B3 fixes round 1: one rule for a positive integer column everywhere (the parts pass's PartsPass.PositiveCount and
        // slot test, TranspilerExpect.TryParseCount / TranspilerRow.TryParse and PatchCounterLayout at run time): decimal
        // digits only (NumberStyles.None, so '01' is 1 and '+1', ' 1', '1.0' are not), at least 1, within Int32
        static bool Positive(string? text) =>
            !string.IsNullOrEmpty(text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1;
        static readonly Regex ReasonRx = new Regex("^(env:[A-Z][A-Z0-9_]*=\\S+|role:host|role:client|process:worker|physical-pad|no-row-yet|post-p1|profile:(hp|dmg)=1)$", RegexOptions.CultureInvariant);
        static readonly Regex HexRx = new Regex("^[0-9A-F]{64}$", RegexOptions.CultureInvariant);
        // M1 B6 fixes round 1 (reviewed; port review 6.7): the parts whose SRC checked at run time that the two targets of
        // one patch method have one body (GetILAsByteArray, which G6 forbids); the check moved to a build/legacy-pins.tsv twin row
        static readonly (string Part, string Method, string Why)[] RequiredTwins =
        {
            ("13-Perf", "PerfPatches::BeforeIsBoss", "SRC PerfPatches.cs:77-79 shared the remembered boss answers only while IsBossMob and IsBossEncounterCombatant were byte-identical; migration design 2.2 row 13 moves that check to the build"),
        };
        // M1 B11 fixes round 1 (verifier findings "part 20's replica and relied-on rows in legacy-pins.tsv are not required by any
        // correctness gate" and "no completeness rule for replica rows"; plant pl17: two rows dropped, G-PATCH passed with legacyPins=77):
        // the reviewed build/legacy-pins.tsv rows a built part needs, exactly one row of that kind, part and member each. Part 20: the
        // 41 distinct bodies of SRC's 45 run-time IL pins that M1 deletes (OptHostRules.ModPins 17 and EntryPins 4, OptClient.Bind's
        // 20 Pin calls, OptMinimapRules.ModPins 4; IsSyncMob, IsSyncMobByType, IsMobHostileToPlayers and
        // DoesLevelMatchCurrentIdentityLocked are pinned twice), CoopSyncFixes' MatchTrackedNativeLevel (T1 replicates it, the only
        // build-time link between T1 and CSF's body, port review risk 4) and the <IsSyncMobByType>b__656_0 closure OptClient.Bind
        // looks up by its compiler name (risk 10). The reason column is the row's note.
        static readonly (string Kind, string Part, string Member, string Why)[] RequiredPins =
        {
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.LobbySession::get_NetRef|NetNode()", "SRC OptClient.cs:228 (OptClient item 1)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers::IsBossMob|Boolean(dc.en.Mob)", "SRC OptClient.cs:230 (OptClient item 8; also part 13's twin row)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::DoesLevelMatchCurrentIdentityLocked|Boolean(dc.pr.Level)", "SRC OptHostRules.cs:188 ModPins and OptClient.cs:217 (T1 and OptClient item 5 replicate its first branch)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::EnsureMobTracked|Void(dc.en.Mob)", "SRC OptClient.cs:215 (OptClient skips it in S)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::FindTrackedMobIndexLocked|Int32(dc.en.Mob)", "SRC OptClient.cs:218 (OptClient item 6 replicates its first branch)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::GetWorldX|Double(dc.Entity)", "SRC OptHostRules.cs:185 ModPins (A3: the near test's callee, pinned only)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::GetWorldY|Double(dc.Entity)", "SRC OptHostRules.cs:186 ModPins (A3: the near test's callee, pinned only)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::HasLocalQueuedOrChargingSkill|Boolean(dc.en.Mob)", "SRC OptClient.cs:223 (OptClient item 9, called through the mod's method)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::Hook_Mob_preUpdate|Void(dc.en.Hook_Mob/orig_preUpdate,dc.en.Mob)", "SRC OptClient.cs:211 (the OptClient target, 165 bytes: the release body S replicates)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsAcquirablePlayerCombatTargetForMob|Boolean(dc.en.Mob,dc.Entity,Boolean)", "SRC OptHostRules.cs:189 ModPins (the T2/T3 transpiler target, 156 bytes; its two anchors IL_0016 and IL_0046)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsClient|Boolean(NetNode)", "SRC OptClient.cs:225 (OptClient item 1)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsClientNetworkAttackActive|Boolean(dc.en.Mob)", "SRC OptClient.cs:221 (OptClient item 7)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsCorpseLikeCombatTargetEntity|Boolean(dc.Entity)", "SRC OptHostRules.cs:194 ModPins (T2's guard chain)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsEntityOnCurrentCombatIdentity|Boolean(dc.Entity)", "SRC OptHostRules.cs:187 ModPins (T1 decides its CoopSyncFixes region itself)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsHardInvalidPlayerTargetEntity|Boolean(dc.Entity)", "SRC OptHostRules.cs:190 ModPins (T2 skips its dominated second call)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsHost|Boolean(NetNode)", "SRC OptClient.cs:224 (OptClient item 1)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsKnownPlayerEntity|Boolean(dc.Entity)", "SRC OptHostRules.cs:195 ModPins (T2's guard chain)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsLevelIdentityReadyLocked|Boolean(dc.pr.Level)", "SRC OptClient.cs:216 (OptClient item 5)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsMobHostileToPlayers|Boolean(dc.en.Mob)", "SRC OptHostRules.cs:179 ModPins and OptClient.cs:214 (A1 replicates it from raw slots; OptClient skips it in state S)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsMobNearAnyRemotePlayer|Boolean(dc.en.Mob,System.Collections.Generic.List`1<dc.Entity>)", "SRC OptHostRules.cs:183 ModPins (A3 runs it first, as a pure test)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsPreservablePlayerCombatTargetEntity|Boolean(dc.Entity)", "SRC OptHostRules.cs:192 ModPins (T2's dominance argument)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsPreservablePlayerCombatTargetForMob|Boolean(dc.en.Mob,dc.Entity)", "SRC OptHostRules.cs:191 ModPins (T2's dominance argument)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsRemotePlayerCombatShell|Boolean(dc.Entity)", "SRC OptHostRules.cs:193 ModPins (T2's dominance argument)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsSyncMob|Boolean(dc.en.Mob)", "SRC OptHostRules.cs:180 ModPins and OptClient.cs:212 (A1 replicates it; OptClient re-tests it in S)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsSyncMobByType|Boolean(dc.en.Mob)", "SRC OptHostRules.cs:181 ModPins and OptClient.cs:213 (A1 and OptClient call it; part of A1's replica)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::IsWithinRangeBox|Boolean(dc.en.Mob,dc.Entity,Double,Double)", "SRC OptHostRules.cs:184 ModPins (A3: the near test's callee, pinned only)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::RefreshClientNetworkAttackState|Void(dc.en.Mob)", "SRC OptClient.cs:220 (OptClient item 7)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::TryActivateHostMobForRemotePlayer|Boolean(dc.en.Mob)", "SRC OptHostRules.cs:182 ModPins (A3: the near test first, its six calls before IL_0047)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::TryLockClientMobAiAuthority|Void(dc.en.Mob)", "SRC OptClient.cs:222 (OptClient item 7)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::UpdateClientMobAiAuthority|Void(dc.en.Mob)", "SRC OptClient.cs:219 (OptClient skips it in S)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::GetPrimaryClient|DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing()", "SRC OptMinimapRules.cs:419 ModPins (OptMinimap calls it as the release does)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::Hook_Game_hasCinematic|Boolean(dc.pr.Hook_Game/orig_hasCinematic,dc.pr.Game)", "SRC OptHostRules.cs:200 EntryPins (T3 calls the handler with PortGame as its orig)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::Hook_Hero_canBeHitBy|Boolean(dc.en.Hook_Hero/orig_canBeHitBy,dc.en.Hero,dc.Entity)", "SRC OptHostRules.cs:199 EntryPins (T3 calls the handler with PortHero as its orig)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::Hook_MiniMap_track|Void(dc.ui.hud.Hook_MiniMap/orig_track,dc.ui.hud.MiniMap,dc.Entity,System.Nullable`1<Int32>,dc.String,System.Nullable`1<Int32>,System.Nullable`1<Boolean>,dc.h2d.Tile,dc.String,dc.String)", "SRC OptMinimapRules.cs:418 ModPins (OptMinimap's counter prefix target)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::IsEntityDownedForCombat|Boolean(dc.Entity)", "SRC OptHostRules.cs:202 EntryPins and OptHostTargets.cs:196 (T2 and T3 guard chains)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::IsLocalBossIntroCineActive|Boolean()", "SRC OptClient.cs:229 (OptClient item 8)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.ModEntry::IsModFakeDeathCine|Boolean(dc.GameCinematic)", "SRC OptHostRules.cs:201 EntryPins (T3: the handler's fake-death cine test)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.MultiplayerModUI.Minimap.Minimapreveal::Hook_MiniMap_initContainers|Void(dc.ui.hud.Hook_MiniMap/orig_initContainers,dc.ui.hud.MiniMap,dc.haxe.io.Bytes)", "SRC OptMinimapRules.cs:420 ModPins (pinned only: it creates the king markers OptMinimap writes)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.MultiplayerModUI.Minimap.Minimapreveal::Hook_MiniMap_postUpdate|Void(dc.ui.hud.Hook_MiniMap/orig_postUpdate,dc.ui.hud.MiniMap)", "SRC OptMinimapRules.cs:417 ModPins (OptMinimap replicates the marker loop, 420 bytes)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.MultiplayerSettingsStorage::EnsureDataNormalizedUnsafe|DeadCellsMultiplayerMod.MultiplayerSettingsData()", "SRC OptClient.cs:227 (OptClient item 2 skips its write-back; M0b changed it: 264 IL bytes, the SRC pin had 259, port review risk 9)"),
            ("replica", "20-Opt", "DeadCellsMultiplayerMod.MultiplayerSettingsStorage::get_EnableMobsSync|Boolean()", "SRC OptClient.cs:226 (OptClient item 2 reads the same value under the same lock)"),
            ("replica", "20-Opt", "CoopSyncFixes::MatchTrackedNativeLevel|Boolean(dc.pr.Level,Boolean&)", "SRC CoopSyncFixes.Branches.cs:48-53, OptHostTargets.cs:23-34, OptClient.cs:311-328 (T1 replicates it; OptClient's guard accepts it; its IL was pinned by OptClient's length 74 and OptHostRules.OwnerPins)"),
            ("relied-on", "20-Opt", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization/<>c::<IsSyncMobByType>b__656_0|Boolean(System.Type)", "SRC OptClient.cs:192, 271 (OptClient's guard list, by the compiler-made name; risk 10 of port review)"),
            // M1 B12a (gaps G7-B12-1 and G11-B12-8 of offline verification and engineering review: the relied-on rows of parts 21, 22, 24, 28, 29
            // and 30 had no completeness rule; deleting one passed every gate): every relied-on row of build/legacy-pins.tsv at the M1
            // exit, its note as the reason
            ("relied-on", "21-BossOutro", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::ApplyClientAnimationStateBeforeUpdate|Void(dc.en.Mob)", "SRC BossOutroPatch.cs:82 (caller 1 of the visual-state guard)"),
            ("relied-on", "21-BossOutro", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::ApplyInterpolatedState|Void(dc.en.Mob)", "SRC BossOutroPatch.cs:83 (caller 2 of the visual-state guard)"),
            ("relied-on", "21-BossOutro", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::ApplyIncomingHostMobAttacks|Void(System.Collections.Generic.IReadOnlyList`1<NetNode/MobAttack>)", "SRC BossOutroPatch.cs:85 (caller 1 of the attack guard; marks applied after)"),
            ("relied-on", "21-BossOutro", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::RetryPendingClientBossAttacks|Void()", "SRC BossOutroPatch.cs:86 (caller 2 of the attack guard; removes, marks applied after)"),
            ("relied-on", "21-BossOutro", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::RunClientAuthoritativeBossDeath|Void(dc.en.Mob,String)", "SRC BossOutroPatch.cs:87 (the boss death apply)"),
            ("relied-on", "22-BossTarget", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::TryMaintainHostBossSurvivorTarget|Void(dc.en.Mob)", "SRC CoopBossTargetRules.cs:61 (role R)"),
            ("relied-on", "22-BossTarget", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::TryRepairHostMobAfterPlayerCombatStateChange|Boolean(dc.en.Mob)", "SRC CoopBossTargetRules.cs:62 (role R)"),
            ("relied-on", "22-BossTarget", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::Hook_Mob_setNemesisTarget|Void(dc.en.Hook_Mob/orig_setNemesisTarget,dc.en.Mob,dc.Entity)", "SRC CoopBossTargetRules.cs:63 (role R)"),
            ("relied-on", "22-BossTarget", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::TrySetNemesisTargetExact|Void(dc.en.Mob,dc.Entity)", "SRC CoopBossTargetRules.cs:64 (role R)"),
            ("relied-on", "22-BossTarget", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::TryResolveSafeBossNemesisTarget|Boolean(dc.en.Mob,dc.Entity,dc.Entity&)", "SRC CoopBossTargetRules.cs:65 (role R)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.ModEntry::ProcessReviveHold|Void(NetNode)", "SRC CoopReviveCostRules.cs:116 (the hold pipeline: calls TryConsumeOneFlask and sends the request only when it returns true)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.ModEntry::FindNearestReviveTarget|DeadCellsMultiplayerMod.ModEntry/RemoteDownedState()", "SRC CoopReviveCostRules.cs:117 (the target choice behind _reviveHoldTargetId; also part 23's transpiler target, slot 14)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.ModEntry::UpdateReviveHintsByProximity|Void()", "SRC CoopReviveCostRules.cs:118 (a caller of ShowReviveHintFor)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.ModEntry::ClearReviveHints|Void()", "SRC CoopReviveCostRules.cs:119 (clears the labels the hint prefix writes)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.ModEntry::GetCurrentLevelId|String()", "SRC CoopReviveCostRules.cs:120 (the reviver's level, read through a delegate: CoopReviveCostPatch.cs:153)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.ModEntry::UpdateFakeDeathFlow|Void(Double)", "SRC CoopReviveCostRules.cs:121 (the per-frame caller of the hold and hint pipeline)"),
            ("relied-on", "29-ReviveCost", "NetNode::HasAnyConnection|Boolean()", "SRC CoopReviveCostRules.cs:122 (the connection test SendPlayerReviveRequest makes; read through a delegate: CoopReviveCostPatch.cs:154)"),
            ("relied-on", "29-ReviveCost", "NetNode::get_id|Int32()", "SRC CoopReviveCostRules.cs:123 (the own id SendPlayerReviveRequest tests; CoopReviveCostPatch.cs:225)"),
            ("relied-on", "29-ReviveCost", "NetNode::SendPlayerReviveRequest|Void(Int32)", "SRC CoopReviveCostRules.cs:124 (the request whose two silent drops CoopReviveCostRules.Decide mirrors)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.RemoteDownedCorpse::SetInteractionLabel|Void(String)", "SRC CoopReviveCostRules.cs:125 (the label sink of the hint prefix; returns early for an unchanged text)"),
            ("relied-on", "29-ReviveCost", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI::PushSystemMessage|Void(String,Double,Double)", "SRC CoopReviveCostRules.cs:126 (the message sink of a payment)"),
            ("relied-on", "24-Combo", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::Hook_Mob_onDamage|Void(dc.en.Hook_Mob/orig_onDamage,dc.en.Mob,dc.tool.atk.AttackData)", "SRC ComboFixPatch.cs:155, 164 (reads the attack intent before orig and sends it as the hit hint; IL pin only)"),
            ("relied-on", "24-Combo", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::EstimateClientAttackDamageHint|Double(Double,Int32,Int32,Boolean)", "SRC ComboFixPatch.cs:156, 165 (passes the intent through into the hint; IL pin only)"),
            ("relied-on", "24-Combo", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization::RunWithSuppressedMobHitSend|Void(System.Action)", "SRC ComboFixPatch.cs:157, 166 (runs the replay synchronously; IL pin only)"),
            ("relied-on", "24-Combo", "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization/<>c__DisplayClass200_0::<TryReplayIncomingSpecialHitReaction>b__0|Void()", "SRC ComboFixPatch.cs:158-159, 161 (the replay closure: synchronous createFromHeroAndHit with the local hero; IL pin only)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI::DrawPartyChip|Void(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot,Int32,Int32,Int32)", "SRC CoopPartyHudPins.cs:29, CoopPartyHudPatch.cs:118 (the base plate geometry under the panel layer; not patched)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI::KingLifeUpdate|Void(dc.en.Hero)", "SRC CoopPartyHudPins.cs:30, CoopPartyHudPatch.cs:119 (the per-frame call order of the plate updates; not patched)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot::get_SlotIndex|Int32()", "SRC CoopPartyHudPins.cs:31, CoopPartyHudPatch.cs:120 (read by the SlotIndex DynamicMethod getter)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot::get_Container|dc.ui.FlowBox()", "SRC CoopPartyHudPins.cs:32, CoopPartyHudPatch.cs:121 (read by the Container DynamicMethod getter)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot::get_LabelBox|dc.h2d.Object()", "SRC CoopPartyHudPins.cs:33, CoopPartyHudPatch.cs:122 (read by the LabelBox DynamicMethod getter: the layer's parent)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot::get_ChipGraphics|dc.h2d.Graphics()", "SRC CoopPartyHudPins.cs:34, CoopPartyHudPatch.cs:123 (read by the ChipGraphics DynamicMethod getter: hidden while the panel shows)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot::get_LabelText|dc.ui.Text()", "SRC CoopPartyHudPins.cs:35, CoopPartyHudPatch.cs:124 (read by the LabelText DynamicMethod getter: hidden while the panel shows)"),
            ("relied-on", "28-PartyHud", "DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI/LifeSlot::get_StatusText|dc.ui.Text()", "SRC CoopPartyHudPins.cs:36, CoopPartyHudPatch.cs:125 (read by the StatusText DynamicMethod getter: hidden while the panel shows)"),
            ("relied-on", "30-TransitionGate", "NetNode::TryGetRemote|Boolean(Int32&,Double&,Double&)", "SRC CoopTransitionGatePins.cs:26, CoopTransitionGatePatch.cs:79 (looked up only to be pinned; the frame tick calls it typed, :288)"),
            ("relied-on", "30-TransitionGate", "NetNode::TryGetRemotePosition|Boolean(Int32,Double&,Double&,String&)", "SRC CoopTransitionGatePins.cs:27, CoopTransitionGatePatch.cs:80 (looked up only to be pinned; the frame tick calls it typed, :305)"),
        };
        // M1 B12a (gap G7-B12-2 of offline verification): the targets a physical-pad reason may name, exactly one row each when
        // the part is built. Part 27 subscribes both pad hooks at every start; the game calls them only while a physical pad is
        // connected, so their counters read 0 in every pad-less C row (build/not-installed.tsv header): the reason excuses a zero
        // counter, never a missing install (the patch-target map's install-list check ignores it)
        static readonly (string Part, string Target, string Why)[] RequiredPhysicalPad =
        {
            ("27-Pad", "event:dc.hxd.Hook_Pad::get_name", "H27-2: PadFixNameBoundary::Invoke, called by the game only for a connected pad (port review 2.2)"),
            ("27-Pad", "event:dc.tool.Hook_Controller::onPadEnabled", "H27-3: PadFixPadBoundary::Invoke, called when the first pad becomes active (port review 2.2)"),
        };
        /// <summary>A legacy-pins.tsv member ("Type::Name|Return(params)", as ILTool prints it) as build/patch-targets.txt spells
        /// the same method ("Type::Name(params)").</summary>
        static string InstallKeyOf(string member)
        {
            int bar = member.IndexOf('|'), open = member.IndexOf('(');
            return bar > 0 && open > bar ? member.Substring(0, bar) + member.Substring(open) : member;
        }
        static readonly string[] DirectHarmony = { "Patch", "Unpatch", "UnpatchSelf", "UnpatchAll", "UnpatchID", "UnpatchCategory", "PatchAll", "PatchAllUncategorized", "PatchCategory", "ReversePatch", "CreateReversePatcher", "CreateProcessor", "CreateClassProcessor" };

        static List<string[]> Rows(string[] lines)
        {
            var list = new List<string[]>();
            foreach (var raw in lines)
            {
                var l = raw.TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                    continue;
                list.Add(l.Split('\t'));
            }

            return list;
        }

        /// <summary>SHA-256 (hex) of the data rows of a committed build-data file as build.ps1 hashes them (Sync-PatchData:
        /// the non-comment lines, trimmed at the end, joined by LF, with a final LF).</summary>
        public static string DataSha(string[] lines)
        {
            var rows = lines.Select(l => l.TrimEnd()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows) + "\n")));
        }

        /// <summary>The bytes of a manifest resource of an assembly, or null.</summary>
        public static byte[]? Resource(string dll, string name)
        {
            using var fs = File.OpenRead(dll);
            using var pe = new PEReader(fs);
            var r = pe.GetMetadataReader();
            foreach (var h in r.ManifestResources)
            {
                var res = r.GetManifestResource(h);
                if (r.GetString(res.Name) != name || !res.Implementation.IsNil)
                    continue;
                var dir = pe.PEHeaders.CorHeader!.ResourcesDirectory;
                if (!pe.PEHeaders.TryGetDirectoryOffset(dir, out var start))
                    return null;
                var all = pe.GetEntireImage().GetContent();
                int at = start + (int)res.Offset;
                int len = all[at] | (all[at + 1] << 8) | (all[at + 2] << 16) | (all[at + 3] << 24);
                return all.Skip(at + 4).Take(len).ToArray();
            }

            return null;
        }

        /// <summary>The module folders "NN-Name" of the TwinCells.Platform.ModuleId enum of a DLL (value -> folder).</summary>
        static SortedDictionary<int, string> ModuleFolders(Meta m)
        {
            var folders = new SortedDictionary<int, string>();
            if (!m.Types.TryGetValue("TwinCells.Platform.ModuleId", out var h))
                return folders;
            foreach (var fh in m.R.GetTypeDefinition(h).GetFields())
            {
                var f = m.R.GetFieldDefinition(fh);
                var c = f.GetDefaultValue();
                if (c.IsNil)
                    continue;
                var blob = m.R.GetBlobReader(m.R.GetConstant(c).Value);
                int v = blob.ReadInt32();
                folders[v] = v.ToString("00", CultureInfo.InvariantCulture) + "-" + m.R.GetString(f.Name);
            }

            return folders;
        }

        static string? OriginOf(Dictionary<string, string> origins, string typeName)
        {
            var x = typeName;
            while (true)
            {
                if (origins.TryGetValue(x, out var o))
                    return o;
                int i = x.LastIndexOf('/');
                if (i < 0)
                    return null;
                x = x.Substring(0, i);
            }
        }

        static string Params(Meta m, MethodDefinition d, string[]? typeArgs = null) => string.Join(",", d.DecodeSignature(m.Sig, typeArgs).ParameterTypes);

        // ------------------------------------------------------------ member resolution (HookHub's rules, any access)
        sealed class Resolver
        {
            readonly List<Meta> _order;
            public Resolver(List<Meta> order) { _order = order; }
            /// <summary>M1 B11b: the assemblies in lookup order (the DCCM resolver's: HookHub.Dccm's order).</summary>
            public IReadOnlyList<Meta> Order => _order;

            public (Meta? M, TypeDefinitionHandle T) Type(string name)
            {
                var n = StripGeneric(name);
                foreach (var m in _order)
                    if (m.Types.TryGetValue(n, out var h))
                        return (m, h);
                return (null, default);
            }

            // a constructed generic "Head`1<A,B>" (HookHub.TypeKey) is looked up by its definition "Head`1"; compiler-made
            // names such as "<>c" keep their brackets. M1 B6b (part 12, the first constructed target type,
            // NetNode/LatestValueQueue`2<System.ValueTuple`2<System.Int32,System.Int32>,NetNode/MobMoveSnapshot>): the head is
            // the shortest prefix that ends in "`<arity>" right before '<' (the greedy form took "...`2<System.ValueTuple`2" of a
            // generic argument for the head), and the arguments are split at their top level
            static readonly Regex Constructed = new Regex("^(.*?`([0-9]+))<(.+)>$", RegexOptions.CultureInvariant);

            static string StripGeneric(string name)
            {
                var m = Constructed.Match(name);
                return m.Success ? m.Groups[1].Value : name;
            }

            /// <summary>The type arguments of a constructed type key (null for a definition name); error when their count is
            /// not the head's arity.</summary>
            public static string[]? TypeArguments(string name, out string? error)
            {
                error = null;
                var m = Constructed.Match(name);
                if (!m.Success)
                    return null;
                var list = new List<string>();
                var text = m.Groups[3].Value;
                int depth = 0, start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '<') depth++;
                    else if (c == '>') { depth--; if (depth < 0) { error = "unbalanced '>' in the type arguments of " + name; return null; } }
                    else if (c == ',' && depth == 0) { list.Add(text.Substring(start, i - start)); start = i + 1; }
                }

                if (depth != 0) { error = "unbalanced '<' in the type arguments of " + name; return null; }
                list.Add(text.Substring(start));
                if (list.Any(a => a.Length == 0)) { error = "an empty type argument in " + name; return null; }
                int arity = int.Parse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture);
                if (list.Count != arity) { error = "a type key with " + list.Count + " type argument(s) for " + m.Groups[1].Value + ", which takes " + arity; return null; }
                return list.ToArray();
            }

            /// <summary>The members a target key names (count 1 = resolved). Kinds: "event:T::E", "T::prefix*", "T::M(*)",
            /// "T::M()", "T::M(p,..)" and ".ctor".</summary>
            public List<string> Resolve(string key, out string? error)
            {
                error = null;
                var found = new List<string>();
                if (key.StartsWith("event:", StringComparison.Ordinal))
                {
                    var body = key.Substring(6);
                    int sep = body.IndexOf("::", StringComparison.Ordinal);
                    if (sep <= 0) { error = "not event:<type>::<name>"; return found; }
                    var (m, t) = Type(body.Substring(0, sep));
                    if (m == null) { error = "type " + body.Substring(0, sep) + " not found"; return found; }
                    foreach (var eh in m.R.GetTypeDefinition(t).GetEvents())
                        if (m.R.GetString(m.R.GetEventDefinition(eh).Name) == body.Substring(sep + 2))
                            found.Add(m.Name + ":" + body);
                    return found;
                }

                int s = key.IndexOf("::", StringComparison.Ordinal);
                if (s <= 0) { error = "no '::' in the key"; return found; }
                var typeName = key.Substring(0, s);
                var member = key.Substring(s + 2);
                var (mm, th) = Type(typeName);
                if (mm == null) { error = "type " + typeName + " not found in TwinCells.dll, the worker, GameProxy.dll or the DCCM refs"; return found; }
                if (member.EndsWith("*", StringComparison.Ordinal) && !member.EndsWith("(*)", StringComparison.Ordinal))
                {
                    // HookHub.Nested: methods of the type and its nested types whose name starts with the prefix
                    var prefix = member.Substring(0, member.Length - 1);
                    void Scan(TypeDefinitionHandle h)
                    {
                        var td = mm.R.GetTypeDefinition(h);
                        foreach (var mh in td.GetMethods())
                            if (mm.R.GetString(mm.R.GetMethodDefinition(mh).Name).StartsWith(prefix, StringComparison.Ordinal))
                                found.Add(KeySig.DefName(mm.R, h) + "::" + mm.R.GetString(mm.R.GetMethodDefinition(mh).Name));
                        foreach (var nh in td.GetNestedTypes())
                            Scan(nh);
                    }

                    if (prefix.Length == 0) { error = "an empty Nested prefix"; return found; }
                    Scan(th);
                    return found;
                }

                int open = member.IndexOf('(');
                if (open <= 0 || !member.EndsWith(")", StringComparison.Ordinal)) { error = "not <name>(<parameters>)"; return found; }
                var name = member.Substring(0, open);
                var given = member.Substring(open + 1, member.Length - open - 2);
                // M1 B6b: a method of a constructed generic type is matched with its type parameters replaced by the key's
                // type arguments (HookHub.Method on typeof(Closed<A,B>) sees the instantiated parameter types)
                var typeArgs = TypeArguments(typeName, out var argError);
                if (argError != null) { error = argError; return found; }
                foreach (var mh in mm.R.GetTypeDefinition(th).GetMethods())
                {
                    var d = mm.R.GetMethodDefinition(mh);
                    var n = mm.R.GetString(d.Name);
                    if (n != name)
                        continue;   // ".ctor" names the instance constructors only (HookHub.Ctor); ".cctor" is never a target
                    var ps = Params(mm, d, typeArgs);
                    if (given == "*" || ps == given)
                        found.Add(typeName + "::" + n + "(" + ps + ")");
                }

                return found;
            }
        }

        // ------------------------------------------------------------ the run
        public static GPatchResult Run(GPatchInput input)
        {
            var res = new GPatchResult();
            var metas = new List<Meta>();
            try
            {
                var main = new Meta(input.Dll);
                metas.Add(main);
                Meta? worker = null;
                if (input.WorkerDll != null)
                {
                    worker = new Meta(input.WorkerDll);
                    metas.Add(worker);
                }

                var gp = System.IO.Path.Combine(input.RefDir, "GameProxy.dll");
                if (!File.Exists(gp))
                    throw new FileNotFoundException("GameProxy.dll is not in RefDir", gp);
                metas.Add(new Meta(gp));
                foreach (var f in Directory.GetFiles(input.RefDir, "*.dll").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(System.IO.Path.GetFileName(f), "GameProxy.dll", StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        var m = new Meta(f);
                        metas.Add(m);
                    }
                    catch (BadImageFormatException)
                    {
                        // a native DLL in the folder (no metadata)
                    }
                    catch (InvalidOperationException)
                    {
                        // no metadata
                    }
                }

                var resolver = new Resolver(metas);
                var dccmOrder = DccmAssemblies.Select(n => metas.FirstOrDefault(m => m.Name == n && !ReferenceEquals(m, main))).Where(m => m != null).Cast<Meta>().ToList();
                var dccmResolver = new Resolver(dccmOrder);
                Check(input, res, main, resolver, dccmResolver);
                // M1 B4a: the Steam worker's string targets (build/worker-targets.tsv), resolved in TwinCells.dll alone
                CheckWorker(input, res, main, worker);
            }
            finally
            {
                foreach (var m in metas)
                    m.Dispose();
            }

            return res;
        }

        static void Check(GPatchInput input, GPatchResult res, Meta main, Resolver resolver, Resolver dccmResolver)
        {
            // ---------- modules, origins, built parts
            var folders = ModuleFolders(main);
            const string guideFolder = "31-CoopGuide";
            bool hasGuide = folders.TryGetValue(31, out var guide) && guide == guideFolder;
            const string difficultyFolder = "33-Difficulty";
            const string difficultyHooks = "TwinCells.Difficulty.CoopDifficultyHooks";
            bool hasDifficulty = folders.TryGetValue(33, out var coreFolder) && coreFolder == difficultyFolder;
            const string lootFolder = "32-SharedLoot";
            const string lootHooks = "TwinCells.Modes.SharedLoot.NativeLoot";
            const string lootRun = "TwinCells.Modes.SharedLoot.SharedLootRun";
            bool hasLoot = folders.TryGetValue(32, out var modeFolder) && modeFolder == lootFolder;
            int legacyFolderCount = folders.Count - (hasGuide ? 1 : 0) - (hasDifficulty ? 1 : 0) - (hasLoot ? 1 : 0);
            if (legacyFolderCount != 30)
                res.Fail("row", "TwinCells.dll", "TwinCells.Platform.ModuleId has " + legacyFolderCount + " Alpha2 values, not 30");
            var folderSet = new HashSet<string>(folders.Values, StringComparer.Ordinal);
            var origins = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var c in Rows(input.TypeOrigin))
                if (c.Length == 2)
                    origins[c[0]] = c[1];
            var built = new HashSet<string>(StringComparer.Ordinal);
            foreach (var o in origins.Values)
                foreach (var p in o.Split('+'))
                    if (p.StartsWith("parts/", StringComparison.Ordinal))
                        built.Add(p.Substring(6));
            if (hasDifficulty && origins.TryGetValue(difficultyHooks, out var difficultyOrigin) && difficultyOrigin == "src")
                built.Add(difficultyFolder);
            if (hasLoot)
            {
                if (origins.TryGetValue(lootHooks, out var lootOrigin) && lootOrigin == "src") built.Add(lootFolder);
                else res.Fail("row", "type-origin.tsv", "SharedLoot owner has no native implementation");
            }
            foreach (var b in built)
                if (!folderSet.Contains(b))
                    res.Fail("row", "type-origin.tsv", "parts/" + b + " is no module folder");
            if (hasGuide && !built.Contains(guideFolder))
                res.Fail("row", "type-origin.tsv", "CoopGuide owner has no compiled part");
            res.NotBuilt = folders.Values.Count(f => f != guideFolder && f != difficultyFolder && f != lootFolder && !built.Contains(f));
            res.Info.Add("modules: " + legacyFolderCount + " Alpha2 folders, built " + (legacyFolderCount - res.NotBuilt) +
                (hasDifficulty ? "; core difficulty=" + (built.Contains(difficultyFolder) ? "built" : "missing") : string.Empty));
            if (input.M1Exit && res.NotBuilt > 0)
                res.Fail("not-built", "type-origin.tsv", res.NotBuilt + " module folder(s) have no compiled part (M1 exit needs notBuilt=0)");

            // ---------- build-data: the committed files are this build's, the DLL embeds what ModuleHost reads
            if (input.BuildPatchTargetsSha != null && !string.Equals(DataSha(input.PatchTargets), input.BuildPatchTargetsSha, StringComparison.OrdinalIgnoreCase))
                res.Fail("build-data", "build/patch-targets.txt", "data rows SHA-256 " + DataSha(input.PatchTargets).Substring(0, 16) + " differ from this build's (build.json " + input.BuildPatchTargetsSha.Substring(0, 16) + ")");
            if (input.BuildPatchMethodsSha != null && !string.Equals(DataSha(input.PatchMethods), input.BuildPatchMethodsSha, StringComparison.OrdinalIgnoreCase))
                res.Fail("build-data", "build/patch-methods.tsv", "data rows SHA-256 " + DataSha(input.PatchMethods).Substring(0, 16) + " differ from this build's (build.json " + input.BuildPatchMethodsSha.Substring(0, 16) + ")");
            var embT = Resource(input.Dll, "TwinCells.Transpilers.tsv");
            var fileT = Encoding.UTF8.GetBytes(string.Join("\n", input.Transpilers.Select(l => l.TrimEnd('\r'))) + (input.Transpilers.Length > 0 ? "\n" : ""));
            if (embT == null)
                res.Fail("build-data", "TwinCells.dll", "resource TwinCells.Transpilers.tsv missing");
            else if (!Rows(Encoding.UTF8.GetString(embT).Split('\n')).Select(c => string.Join("\t", c)).SequenceEqual(Rows(input.Transpilers).Select(c => string.Join("\t", c))))
                res.Fail("build-data", "TwinCells.dll", "resource TwinCells.Transpilers.tsv differs from build/transpilers.tsv (" + embT.Length + " vs " + fileT.Length + " bytes)");
            var embP = Resource(input.Dll, "TwinCells.PatchMethods.tsv");
            if (embP == null)
                res.Fail("build-data", "TwinCells.dll", "resource TwinCells.PatchMethods.tsv missing");
            else if (!Rows(Encoding.UTF8.GetString(embP).Split('\n')).Select(c => string.Join("\t", c)).SequenceEqual(Rows(input.PatchMethods).Select(c => string.Join("\t", c))))
                res.Fail("build-data", "TwinCells.dll", "resource TwinCells.PatchMethods.tsv differs from build/patch-methods.tsv");

            // ---------- worker targets: M1 B4a, CheckWorker (after this check)

            // ---------- patch-targets.txt
            var installs = new List<(string Part, string Kind, string Target, string Method)>();
            var targetKinds = new SortedDictionary<string, string>(StringComparer.Ordinal);
            int line = 0;
            foreach (var c in Rows(input.PatchTargets))
            {
                line++;
                string where = "build/patch-targets.txt row " + line;
                if (c.Length != 9) { res.Fail("row", where, "9 columns (part, kind, target, method, owner, priority, before, after, site) expected, got " + c.Length); continue; }
                if (!folderSet.Contains(c[0])) { res.Fail("row", where, "part " + c[0] + " is no module folder"); continue; }
                if (!built.Contains(c[0])) res.Fail("row", where, "part " + c[0] + " has an install but no compiled type");
                if (Array.IndexOf(InstallKinds, c[1]) < 0) { res.Fail("row", where, "kind " + c[1] + " unknown"); continue; }
                if (!MethodKeyRx.IsMatch(c[3])) res.Fail("row", where, "method " + c[3] + " is not Type::Method");
                installs.Add((c[0], c[1], c[2], c[3]));
                targetKinds[c[2]] = c[2].StartsWith("dccm:", StringComparison.Ordinal) ? "dccm" : c[2].StartsWith("event:", StringComparison.Ordinal) ? "event" : "typed";
            }

            // ---------- dccm-targets.txt
            var dccmRows = new List<(string Kind, string Part, string Key)>();
            // M1 B11b (gap G6-B7-2): the reviewed name rows (part, method, lookup string) and their row numbers
            var nameRows = new List<(string Part, string Method, string Text, int Line)>();
            line = 0;
            foreach (var c in Rows(input.DccmTargets))
            {
                line++;
                string where = "build/dccm-targets.txt row " + line;
                if (c.Length < 3 || c.Length > 4) { res.Fail("row", where, "3 columns (kind, part, key) and an optional note expected, got " + c.Length); continue; }
                if (c[0] != "target" && c[0] != "bind" && c[0] != "name") { res.Fail("row", where, "kind " + c[0] + " is not target, bind or name"); continue; }
                if (!folderSet.Contains(c[1])) { res.Fail("row", where, "part " + c[1] + " is no module folder"); continue; }
                if (dccmRows.Any(d => d.Kind == c[0] && d.Part == c[1] && d.Key == c[2])) { res.Fail("row", where, "duplicate row"); continue; }
                dccmRows.Add((c[0], c[1], c[2]));
                if (c[0] == "name")
                {
                    // M1 B11b: name <part> <Type::Method> "<string>": a by-name lookup string of that part method that names a
                    // member of a DCCM type but reads no DCCM member there (reviewed; the note says what it reads)
                    var nm = NameRowRx.Match(c[2]);
                    if (!nm.Success) { res.Fail("row", where, "a name row is <Type::Method> \"<string>\""); continue; }
                    nameRows.Add((c[1], nm.Groups[1].Value, nm.Groups[2].Value, line));
                    continue;
                }

                if (c[0] == "target")
                {
                    if (!c[2].StartsWith("dccm:", StringComparison.Ordinal)) { res.Fail("row", where, "a target row is dccm:<type>::<member>(<signature>)"); continue; }
                    var found = dccmResolver.Resolve(c[2].Substring(5), out var err);
                    if (err != null || found.Count != 1)
                        res.Fail("dccm", where, c[2] + " resolves to " + (err ?? found.Count + " member(s)") + " in the pinned DCCM assemblies (" + string.Join(", ", DccmAssemblies) + "), not to exactly one");
                    else
                        res.Dccm++;
                }
                else if (c[2].EndsWith(")", StringComparison.Ordinal) && c[2].IndexOf('(') > c[2].IndexOf("::", StringComparison.Ordinal) && c[2].IndexOf("::", StringComparison.Ordinal) > 0)
                {
                    // M1 B6a (G3-P-3, part 09): bind Type::Method(<signature>) names one overload of an overloaded DCCM method by
                    // the parameter type keys of HookHub.TypeKey, as a target row does (SRC ChainCache.cs:152 binds
                    // UtilityDelegates.Bind(Delegate, object, Type), one of three Bind overloads)
                    var bound = dccmResolver.Resolve(c[2], out var berr);
                    if (berr != null || bound.Count != 1)
                        res.Fail("dccm", where, c[2] + " resolves to " + (berr ?? bound.Count + " member(s)") + " in the pinned DCCM assemblies (" + string.Join(", ", DccmAssemblies) + "), not to exactly one");
                }
                else
                {
                    // bind: Type::member, a declared field, method (any signature, unique name) or property of that name
                    int sep = c[2].IndexOf("::", StringComparison.Ordinal);
                    if (sep <= 0) { res.Fail("row", where, "a bind row is <type>::<member>"); continue; }
                    var (m, t) = dccmResolver.Type(c[2].Substring(0, sep));
                    var name = c[2].Substring(sep + 2);
                    int n = 0;
                    if (m != null)
                    {
                        var td = m.R.GetTypeDefinition(t);
                        n += td.GetFields().Count(h => m.R.GetString(m.R.GetFieldDefinition(h).Name) == name);
                        n += td.GetMethods().Count(h => m.R.GetString(m.R.GetMethodDefinition(h).Name) == name);
                        n += td.GetProperties().Count(h => m.R.GetString(m.R.GetPropertyDefinition(h).Name) == name);
                    }

                    if (n != 1)
                        res.Fail("dccm", where, c[2] + " names " + (m == null ? "a type that no DCCM assembly declares" : n + " declared members") + ", not exactly one");
                }
            }

            // ---------- targets of the installs
            foreach (var kv in targetKinds)
            {
                res.Targets++;
                string key = kv.Key;
                if (kv.Value == "dccm")
                {
                    var parts = installs.Where(i => i.Target == key).Select(i => i.Part).Distinct().ToList();
                    foreach (var p in parts)
                        if (!dccmRows.Any(d => d.Kind == "target" && d.Part == p && d.Key == key))
                            res.Fail("dccm", "build/patch-targets.txt", key + " (part " + p + ") has no target row in build/dccm-targets.txt");
                    continue;
                }

                if (kv.Value == "typed")
                    res.Typed++;
                var found = resolver.Resolve(key, out var err);
                if (err != null || found.Count != 1)
                    res.Fail("target", key, "resolves to " + (err ?? found.Count + " member(s) of any access") + ", not to exactly one");
            }

            foreach (var d in dccmRows.Where(d => d.Kind == "target" && built.Contains(d.Part)))
                if (!installs.Any(i => i.Part == d.Part && i.Target == d.Key))
                    res.Fail("dccm", "build/dccm-targets.txt", d.Key + " of built part " + d.Part + " is used by no install (stale row)");

            // ---------- manual-targets.tsv
            if (input.ManualTargets != null)
            {
                line = 0;
                foreach (var c in Rows(input.ManualTargets))
                {
                    line++;
                    string where = "build/manual-targets.tsv row " + line;
                    if (c.Length < 2) { res.Fail("row", where, "2 columns (part, target) and an optional note expected"); continue; }
                    if (!installs.Any(i => i.Part == c[0] && i.Target == c[1]))
                        res.Fail("manual", where, c[1] + " is no install target of " + c[0]);
                }
            }

            // ---------- the DLL: direct installs, slot-less reports, name-only designators in part types
            var ops = Ops();
            // M1 B11b (gap G6-B7-2): the by-name lookup strings of part methods (LookupScan), checked against dccm-targets.txt below
            string? PartOfType(string typeName)
            {
                if (hasDifficulty && (typeName == difficultyHooks || typeName.StartsWith(difficultyHooks + "/", StringComparison.Ordinal)))
                    return difficultyFolder;
                if (hasLoot && (typeName == lootHooks || typeName.StartsWith(lootHooks + "/", StringComparison.Ordinal) ||
                    typeName == lootRun || typeName.StartsWith(lootRun + "/", StringComparison.Ordinal)))
                    return lootFolder;
                var o = OriginOf(origins, typeName);
                var p = o?.Split('+').FirstOrDefault(s => s.StartsWith("parts/", StringComparison.Ordinal));
                return p?.Substring(6);
            }

            // Each run-owned native event must have exactly one typed add and remove.
            var modeAccessors = new HashSet<(string Owner,string Accessor)>();
            if (hasLoot)
            {
                foreach (var target in new[] { "dc.en.Hook__Loot::create", "dc.Hook_Entity::init",
                    "dc.en.inter.Hook_ItemDrop::init", "dc.Hook_Entity::destroy",
                    "dc.tool.weap.Hook_CupidityDagger::dropAdditionalGold", "dc.tool.weap.Hook_GoldDigger::dropGold",
                    "dc.en.inter.Hook_TreasureChest::onCooldownEnd", "dc.en.Hook_Mob::dropLoot",
                    "dc.pr.Hook_Level::updatedDelayedLoots", "dc.hl.types.Hook_ArrayObj::remove",
                    "dc.en.loot.Hook_Gem::pickUp", "dc.en.loot.Hook_Gem::pickUpByEntity", "dc.en.inter.Hook_ItemDrop::recycle",
                    "dc.en.Hook_Hero::dropAndUpdateItem", "dc.en.Hook_Hero::onAfterPickItem" })
                    foreach (string op in new[] { "add_", "remove_" })
                        modeAccessors.Add((lootHooks,target.Replace("::", "::" + op)));
                foreach (var target in new[] { "dc.ui.Hook_ReplaceItem::onValidate", "dc.ui.Hook_ReplaceSingleItem::onValidate",
                    "dc.ui.Hook_ReplaceItemWithDual::onValidate", "dc.en.Hook_Hero::onItemRecycling",
                    "dc.en.Hook_Hero::addMoney", "dc.en.Hook_Hero::substractMoney",
                    "dc.en.inter.Hook_BreakableProp::onDie", "dc.en.inter.Hook_GoldNugget::onDie",
                    "dc.en.inter.Hook_PileOfGold::drop", "dc.en.inter.Hook_PiggyBank::drop", "dc.en.Hook_VaniaTorch::onDamage" })
                    foreach (string op in new[] { "add_", "remove_" })
                        modeAccessors.Add((lootRun,target.Replace("::", "::" + op)));
            }

            var lookupScan = new LookupScan(main, ops, PartOfType);
            var lookups = new List<(string Part, string Where, string Text, string How)>();
            int typedElsewhere = 0;
            foreach (var th in main.R.TypeDefinitions)
            {
                var tname = KeySig.DefName(main.R, th);
                var tpart = PartOfType(tname);
                if (tpart == null)
                    continue;
                foreach (var mh in main.R.GetTypeDefinition(th).GetMethods())
                {
                    var md = main.R.GetMethodDefinition(mh);
                    if (md.RelativeVirtualAddress == 0)
                        continue;
                    var il = main.Pe.GetMethodBody(md.RelativeVirtualAddress).GetILBytes();
                    if (il == null)
                        continue;
                    var ins = Decode(main, il, ops);
                    var where = tname + "::" + main.R.GetString(md.Name);
                    for (int k = 0; k < ins.Count; k++)
                        if (ins[k].Op == "ldstr" && ins[k].Str != null && lookupScan.Use(ins, k) is string how)
                        {
                            // a lookup on typeof(T) of a type no DCCM assembly declares reads no DCCM member
                            var receiver = LookupScan.TypeOfReceiver(ins, k);
                            if (receiver != null && dccmResolver.Type(receiver).M == null)
                            {
                                typedElsewhere++;
                                continue;
                            }

                            lookups.Add((tpart, where, ins[k].Str!.Substring(1, ins[k].Str!.Length - 2), receiver == null ? how : how + " on typeof(" + receiver + ")"));
                        }
                    for (int k = 0; k < ins.Count; k++)
                    {
                        var x = ins[k];
                        if (x.Callee == null)
                            continue;
                        var (owner, member, sig) = x.Callee.Value;
                        if (tpart == lootFolder && modeAccessors.Remove((tname,owner + "::" + member))) continue;
                        if (owner == "HarmonyLib.Harmony" && Array.IndexOf(DirectHarmony, member) >= 0 ||
                            owner == "System.Reflection.EventInfo" && (member == "AddEventHandler" || member == "RemoveEventHandler") ||
                            (member.StartsWith("add_", StringComparison.Ordinal) || member.StartsWith("remove_", StringComparison.Ordinal)) && LastSegment(owner).StartsWith("Hook_", StringComparison.Ordinal))
                        {
                            res.Direct++;
                            res.Fail("direct", where, "calls " + owner + "::" + member + " (parts install through HookHub only)");
                        }

                        if (owner == "TwinCells.Platform.HookHub" && member == "Matched" && sig == "(System.Int32)")
                            res.Fail("report", where, "HookHub.Matched(int) without a slot (the parts pass inserts the slot of the transpiler's build/transpilers.tsv row)");
                        if (owner == "TwinCells.Platform.HookHub" && (member == "Method" || member == "Ctor"))
                            NameOnly(res, resolver, ins, k, member, where);
                        if (owner == "TwinCells.Platform.HookHub" && IsDesignator(member) && FieldFed(ins, k, member))
                        {
                            res.NonConstant++;
                            res.Fail("non-constant", where, "an argument of HookHub." + member + " is loaded from a field (D-M1-23: typeof, nameof, constants, helper parameters, foreach items)");
                        }
                    }
                }
            }

            foreach (var missing in modeAccessors) res.Fail("direct", missing.Owner, "missing typed run event accessor " + missing.Accessor);

            // ---------- M1 B11b (gap G6-B7-2 of offline verification, G3-P-3): DCCM bind-row completeness. A by-name lookup
            // string of a built part (LookupScan) that is the name of a field, method or property declared by a type of the pinned
            // DCCM assemblies (HookHub.Dccm's order; delegate and compiler-made types left out) needs a bind or target row of its
            // part whose member has that name, or a reviewed name row for that method and string (it reads a member of another
            // type there). The receiver type of a lookup is not known from the IL, so the rule is by name (a bind row of the part
            // with that member name covers every site of the string); a name row of a built part that matches no such lookup is stale.
            var dccmNames = DccmMemberNames(dccmResolver.Order);
            var usedNameRows = new HashSet<int>();
            foreach (var l in lookups.Distinct())
            {
                if (!dccmNames.TryGetValue(l.Text, out var types))
                    continue;
                res.DccmLookups++;
                bool bound = dccmRows.Any(d => d.Part == l.Part && (d.Kind == "bind" || d.Kind == "target") && DccmRowMember(d.Key) == l.Text);
                var named = nameRows.Where(n => n.Part == l.Part && n.Method == l.Where && n.Text == l.Text).Select(n => n.Line).ToList();
                foreach (var n in named)
                    usedNameRows.Add(n);
                if (bound && named.Count > 0)
                    res.Fail("dccm-bind", "build/dccm-targets.txt row " + named[0], "name row " + l.Where + " \"" + l.Text + "\" is redundant: part " + l.Part + " has a bind or target row naming '" + l.Text + "'");
                if (bound)
                    res.DccmBound++;
                else if (named.Count > 0)
                    res.DccmNamed++;
                else
                    res.Fail("dccm-bind", l.Where, "ldstr \"" + l.Text + "\" (" + l.How + ") names a member of DCCM type(s) " + string.Join(", ", types.Take(4)) + (types.Count > 4 ? " (+" + (types.Count - 4) + ")" : "") +
                                                    ": part " + l.Part + " has no bind row naming '" + l.Text + "' in build/dccm-targets.txt and no reviewed name row '" + l.Where + " \"" + l.Text + "\"'");
            }

            foreach (var n in nameRows.Where(n => built.Contains(n.Part) && !usedNameRows.Contains(n.Line)))
                res.Fail("dccm-bind", "build/dccm-targets.txt row " + n.Line, "name row " + n.Method + " \"" + n.Text + "\" of built part " + n.Part + " matches no by-name lookup of a DCCM member name in that method (stale row)");
            res.Info.Add("dccm lookups: " + lookups.Distinct().Count() + " by-name lookup string(s) of built parts on a Type value or a DCCM typeof (" + typedElsewhere + " more on typeof of a non-DCCM type); " +
                         res.DccmLookups + " name a DCCM member: " + res.DccmBound + " with a bind or target row of their part, " + res.DccmNamed + " with a reviewed name row");

            // ---------- counters: patch-methods.tsv
            var pm = new List<(int Slot, string Sub, string Part, string Kind, string Method, string Target)>();
            line = 0;
            foreach (var c in Rows(input.PatchMethods))
            {
                line++;
                string where = "build/patch-methods.tsv row " + line;
                if (c.Length != 6) { res.Fail("row", where, "6 columns (slot, sub, part, kind, method, target) expected, got " + c.Length); continue; }
                if (!Positive(c[0])) { res.Fail("row", where, "slot " + c[0] + " is not a positive integer"); continue; }
                if (!folderSet.Contains(c[2])) { res.Fail("row", where, "part " + c[2] + " is no module folder"); continue; }
                if (!MethodKeyRx.IsMatch(c[4])) { res.Fail("row", where, "method " + c[4] + " is not Type::Method"); continue; }
                pm.Add((int.Parse(c[0], CultureInfo.InvariantCulture), c[1], c[2], c[3], c[4], c[5]));
            }

            var slots = pm.GroupBy(p => p.Slot).OrderBy(g => g.Key).ToList();
            res.Slots = slots.Count;
            // the parts pass's subSlots: per multi-target method its Harmony targets plus the direct sub-slot (D-M1-03)
            res.SubSlots = pm.Count(p => p.Sub != "-");
            res.PatchMethods = pm.Select(p => p.Method).Distinct().Count();
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i].Key != i + 1)
                    res.Fail("counter", "build/patch-methods.tsv", "slots are not 1.." + slots.Count + " (slot " + slots[i].Key + " at position " + (i + 1) + ")");
                var methods = slots[i].Select(p => p.Method).Distinct().ToList();
                if (methods.Count != 1) { res.Fail("counter", "build/patch-methods.tsv", "slot " + slots[i].Key + " names " + methods.Count + " methods"); continue; }
                // a multi-target method (Harmony prefix/postfix/finalizer on two or more targets) has a direct row (sub 0) and one
                // positive sub per target in ordinal target order; any other method has subs '-'.
                bool multi = slots[i].Any(p => p.Sub == "0" && p.Kind == "direct" && p.Target == "-");
                var harmony = slots[i].Where(p => p.Kind == "prefix" || p.Kind == "postfix" || p.Kind == "finalizer").Select(p => p.Target).Distinct().Count();
                if (multi != (harmony > 1))
                    res.Fail("counter", methods[0], "slot " + slots[i].Key + ": " + harmony + " Harmony target(s) but " + (multi ? "a" : "no") + " direct sub-slot row (multi-target = two or more, D-M1-03)");
                foreach (var p in slots[i].Where(p => !(p.Sub == "0" && p.Kind == "direct")))
                    if (multi ? !Positive(p.Sub) : p.Sub != "-")
                        res.Fail("counter", methods[0], "slot " + slots[i].Key + " row " + p.Kind + " " + p.Target + ": sub " + p.Sub + " (" + (multi ? "a positive sub-slot" : "'-'") + " expected)");
                var targets = slots[i].Where(p => Positive(p.Sub)).OrderBy(p => p.Target, StringComparer.Ordinal).ToList();
                if (multi && (targets.Count != harmony || targets.Where((p, index) => p.Sub != (index + 1).ToString(CultureInfo.InvariantCulture)).Any()))
                    res.Fail("counter", methods[0], "sub-slots must be 1..n in ordinal target order");
                CounterInIl(res, main, ops, slots[i].Key, methods[0], multi, targets.Count);
            }

            // the counted methods of the installs (each has its subfeatures.tsv row below, a transpiler included)
            var counted = installs.Where(i => Array.IndexOf(CountedKinds, i.Kind) >= 0).Select(i => (i.Part, i.Method)).Distinct().ToList();
            // every install with a counter of its own has its counter row: same part, method and target, kind = the install's
            // kind (a native hook's probe: "probe"), as the parts pass writes them. M1 B3 fixes round 2 (verifier finding
            // "G-PATCH fails every build that contains a transpiler install"): a transpiler has no counter row (D-M1-03; the
            // parts pass counts only its build/transpilers.tsv helpers, kind "helper", and writes no row for the transpiler)
            var withRow = installs.Where(i => CounterRowKind(i.Kind) != null).ToList();
            foreach (var i in withRow)
            {
                var use = CounterRowKind(i.Kind);
                if (!pm.Any(p => p.Part == i.Part && p.Method == i.Method && p.Kind == use && p.Target == i.Target))
                    res.Fail("counter", i.Method, "the " + i.Kind + " install on " + i.Target + " (" + i.Part + ") has no build/patch-methods.tsv row (" + use + ", that target)");
            }
            var rowMethods = withRow.Select(i => (i.Part, i.Method)).Distinct().ToList();
            foreach (var p in pm.Select(p => (p.Part, p.Method)).Distinct())
                if (!rowMethods.Contains(p) && !TranspilerHelpers(input.Transpilers).Contains(p))
                    res.Fail("counter", p.Method, "a build/patch-methods.tsv method of " + p.Part + " is no counted method of an install and no transpiler helper (stale row)");

            // ---------- subfeatures.tsv
            var subs = new List<(string Part, string Source, string Method)>();
            line = 0;
            foreach (var c in Rows(input.Subfeatures))
            {
                line++;
                string where = "build/subfeatures.tsv row " + line;
                if (c.Length < 4 || c.Length > 5) { res.Fail("row", where, "4 columns (part, source, method, sub-feature) and an optional note expected, got " + c.Length); continue; }
                if (!folderSet.Contains(c[0])) { res.Fail("row", where, "part " + c[0] + " is no module folder"); continue; }
                if (c[1] != "parts" && c[1] != "worker") { res.Fail("row", where, "source " + c[1] + " is not parts or worker"); continue; }
                if (c[1] == "worker" && c[0] != "18-SteamInvite") { res.Fail("row", where, "only part 18 has worker methods"); continue; }
                if (!MethodKeyRx.IsMatch(c[2]) || c[3].Trim().Length == 0) { res.Fail("row", where, "method Type::Method and a sub-feature expected"); continue; }
                subs.Add((c[0], c[1], c[2]));
            }

            foreach (var (part, method) in counted)
            {
                int n = subs.Count(s => s.Part == part && s.Method == method && s.Source == "parts");
                if (n != 1)
                    res.Fail("subfeature", method, "the counted method of a " + part + " install has " + n + " build/subfeatures.tsv rows, not one");
            }

            foreach (var s in subs.Where(s => s.Source == "parts" && built.Contains(s.Part)))
                if (!counted.Contains((s.Part, s.Method)))
                    res.Fail("subfeature", s.Method, "a build/subfeatures.tsv row of built part " + s.Part + " names no counted method of an install (stale row)");

            // ---------- transpilers.tsv
            var trows = new List<(int Slot, string Part, string Transpiler, string Target, string Mode)>();
            line = 0;
            foreach (var c in Rows(input.Transpilers))
            {
                line++;
                string where = "build/transpilers.tsv row " + line;
                if (c.Length != 7 && c.Length != 8) { res.Fail("transpiler", where, "7 columns (slot, part, transpiler, target, expected, reported|selfAsserted, helpers) and an optional note expected, got " + c.Length); continue; }
                if (!Positive(c[0])) { res.Fail("transpiler", where, "slot " + c[0] + " is not a positive integer"); continue; }
                if (!folderSet.Contains(c[1])) { res.Fail("transpiler", where, "part " + c[1] + " is no module folder"); continue; }
                if (!MethodKeyRx.IsMatch(c[2]) || c[3].Trim().Length == 0) { res.Fail("transpiler", where, "transpiler Type::Method and a target expected"); continue; }
                if (!Positive(c[4])) { res.Fail("transpiler", where, "expected count '" + c[4] + "' is not one positive integer"); continue; }
                if (c[5] != "reported" && c[5] != "selfAsserted") { res.Fail("transpiler", where, "mode " + c[5] + " is not reported or selfAsserted"); continue; }
                if (c[5] == "selfAsserted" && c[1] != "18-SteamInvite") { res.Fail("transpiler", where, "selfAsserted is part 18's mode only (D-M1-24)"); continue; }
                if (c[6] != "-" && c[6].Split(',').Any(h => !MethodKeyRx.IsMatch(h))) { res.Fail("transpiler", where, "helpers '" + c[6] + "' are not '-' or Type::Method,..."); continue; }
                trows.Add((int.Parse(c[0], CultureInfo.InvariantCulture), c[1], c[2], c[3], c[5]));
            }

            var tslots = trows.Select(t => t.Slot).OrderBy(x => x).ToList();
            for (int i = 0; i < tslots.Count; i++)
                if (tslots[i] != i + 1)
                {
                    res.Fail("transpiler", "build/transpilers.tsv", "slots are not 1.." + tslots.Count + " (" + string.Join(",", tslots) + ")");
                    break;
                }

            res.Transpilers = trows.Count;
            res.Reported = trows.Count(t => t.Mode == "reported");
            res.SelfAsserted = trows.Count(t => t.Mode == "selfAsserted");
            foreach (var i in installs.Where(i => i.Kind == "transpiler"))
                if (!trows.Any(t => t.Part == i.Part && t.Transpiler == i.Method && t.Target == i.Target))
                    res.Fail("transpiler", i.Method, "the transpiler install of " + i.Part + " on " + i.Target + " has no build/transpilers.tsv row");
            foreach (var t in trows.Where(t => built.Contains(t.Part) && t.Mode == "reported"))
                if (!installs.Any(i => i.Kind == "transpiler" && i.Part == t.Part && i.Method == t.Transpiler && i.Target == t.Target))
                    res.Fail("transpiler", "build/transpilers.tsv slot " + t.Slot, t.Transpiler + " on " + t.Target + " of built part " + t.Part + " is no install (stale row)");
            if (input.M1Exit && (res.Transpilers != 22 || res.Reported != 14 || res.SelfAsserted != 8))
                res.Fail("transpiler", "build/transpilers.tsv", "M1 exit needs transpilers=22 reported=14 selfAsserted=8 (D-M1-24), not " + res.Transpilers + "/" + res.Reported + "/" + res.SelfAsserted);

            // ---------- not-installed.tsv
            line = 0;
            foreach (var c in Rows(input.NotInstalled))
            {
                line++;
                string where = "build/not-installed.tsv row " + line;
                if (c.Length < 3 || c.Length > 4) { res.Fail("row", where, "3 columns (part, target, reason) and an optional note expected, got " + c.Length); continue; }
                if (!folderSet.Contains(c[0])) { res.Fail("row", where, "part " + c[0] + " is no module folder"); continue; }
                if (!ReasonRx.IsMatch(c[2]))
                { res.Fail("row", where, "reason " + c[2] + " is not env:<VAR>=<v>, role:host, role:client, process:worker, physical-pad, no-row-yet, post-p1 or profile:hp=1 / profile:dmg=1"); continue; }
                if (c[2].StartsWith("profile:", StringComparison.Ordinal) && c[0] != difficultyFolder)
                { res.Fail("row", where, "profile reasons apply to " + difficultyFolder + " only"); continue; }
                // M1 B12b (gap G12-B12b-4): an env: reason names a switch of docs/switches.md (pinned to SwitchTable.Describe() by
                // SwitchesDocTests), so a misspelt VAR cannot excuse an absence.
                if (c[2].StartsWith("env:", StringComparison.Ordinal))
                {
                    int equals = c[2].IndexOf('=');
                    var name = c[2].Substring(4, equals - 4);
                    if (input.SwitchNames != null && !input.SwitchNames.Contains(name))
                        res.Fail("not-installed", where, "env reason names " + name + ", which is no switch name of docs/switches.md");
                }
                if (built.Contains(c[0]) && c[2] != "process:worker" && !installs.Any(i => i.Part == c[0] && i.Target == c[1]))
                    res.Fail("not-installed", where, c[1] + " is no install target of built part " + c[0]);
                if (c[2] == "post-p1")
                {
                    var prefix = c[0] == "27-Pad" ? "DualSenseHooks::" : c[0] == guideFolder ? "TwinCells.CoopGuide.CoopGuidePart::" : null;
                    if (prefix == null || (built.Contains(c[0]) && !installs.Any(i =>
                        i.Part == c[0] && i.Target == c[1] && i.Method.StartsWith(prefix, StringComparison.Ordinal))))
                        res.Fail("not-installed", where, "post-p1 is reserved for the M2 DualSense and CoopGuide installs");
                }
                if (c[2] == "physical-pad" && !RequiredPhysicalPad.Any(r => r.Part == c[0] && r.Target == c[1]))
                    res.Fail("not-installed", where, "physical-pad is the reason of part 27's two pad hooks only (" + string.Join(", ", RequiredPhysicalPad.Select(r => r.Target)) + "), not of " + c[0] + " " + c[1]);
            }
            if (input.SwitchNames == null && input.M1Exit)
                res.Fail("not-installed", "docs/switches.md", "missing (the M1 exit checks every env: reason against the switch names)");
            // M1 B12a (gap G7-B12-2): a built part of RequiredPhysicalPad has exactly one physical-pad row per listed target
            foreach (var rp in RequiredPhysicalPad)
            {
                if (!built.Contains(rp.Part))
                    continue;
                int n = Rows(input.NotInstalled).Count(c => c.Length >= 3 && c[0] == rp.Part && c[1] == rp.Target && c[2] == "physical-pad");
                if (n != 1)
                    res.Fail("not-installed", "build/not-installed.tsv", "built part " + rp.Part + " has " + n + " physical-pad row(s) for " + rp.Target + ", not 1 (" + rp.Why + ")");
            }

            // ---------- docs/rewrite-targets.tsv (M1 B12a): every "no patch" row names one member (target rules above)
            if (input.RewriteTargets == null)
            {
                if (input.M1Exit) res.Fail("rewrite-target", "docs/rewrite-targets.tsv", "missing (the M1 exit needs its plan corrections checked)");
            }
            else
            {
                // M1 B12a fixes, round 1: the location is the file line (a hand-kept file with comment blocks), and the info line
                // counts the rows that resolved, so it never claims a resolution the check refused
                int noPatch = 0, resolved = 0, fileLine = 0;
                foreach (var raw in input.RewriteTargets)
                {
                    fileLine++;
                    var l = raw.TrimEnd('\r');
                    if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                        continue;
                    var c = l.Split('\t');
                    if (c.Length < 6 || c[5] != "no patch")
                        continue;
                    noPatch++;
                    var found = resolver.Resolve(c[2], out var rerr);
                    if (rerr != null || found.Count != 1)
                        res.Fail("rewrite-target", "docs/rewrite-targets.tsv line " + fileLine.ToString(CultureInfo.InvariantCulture), c[0] + ": the 'no patch' key " + c[2] + " resolves to " + found.Count + " member(s), not one" + (rerr != null ? " (" + rerr + ")" : ""));
                    else
                        resolved++;
                }

                res.Info.Add("rewrite targets: " + resolved + "/" + noPatch + " 'no patch' row(s) of docs/rewrite-targets.tsv resolved to one member (plan corrections)");
                // M1 B12b (gap G12-B12b-3): an emptied or comments-only file has no plan correction left; the M1 exit needs PLAN 9.1's
                if (input.M1Exit && noPatch == 0)
                    res.Fail("rewrite-target", "docs/rewrite-targets.tsv", "no 'no patch' row (the M1 exit needs PLAN 9.1's plan corrections; an emptied or comments-only file?)");
            }

            // ---------- docs/patch-target-map.tsv (M1 B12b): the committed map equals a fresh generation (migration design section 6, last
            // paragraph); G-PATCH.ps1 runs build/gen-patch-target-map.ps1 on the same repository data with the committed P1 counter
            // digest and R evidence and hands both texts in (line by line, line ends ignored)
            if (input.MapCommitted == null)
            {
                if (input.M1Exit) res.Fail("map", "docs/patch-target-map.tsv", "missing (the M1 exit needs the committed map, batch B12b)");
            }
            else if (input.MapFresh == null)
                res.Fail("map", "docs/patch-target-map.tsv", "no fresh generation to compare with: " + (input.MapFreshError ?? "unknown error"));
            else
            {
                int at = -1;
                for (int i = 0; i < Math.Max(input.MapCommitted.Length, input.MapFresh.Length); i++)
                {
                    string? a = i < input.MapCommitted.Length ? input.MapCommitted[i].TrimEnd('\r') : null, b = i < input.MapFresh.Length ? input.MapFresh[i].TrimEnd('\r') : null;
                    if (!string.Equals(a, b, StringComparison.Ordinal)) { at = i; break; }
                }
                if (at >= 0)
                {
                    string Cut(string? s) => s == null ? "(no line)" : s.Length > 160 ? s.Substring(0, 160) + "..." : s;
                    res.Fail("map", "docs/patch-target-map.tsv line " + (at + 1).ToString(CultureInfo.InvariantCulture), "differs from a fresh generation (committed " + input.MapCommitted.Length + " lines, fresh " + input.MapFresh.Length + "): committed '" + Cut(at < input.MapCommitted.Length ? input.MapCommitted[at] : null) + "', fresh '" + Cut(at < input.MapFresh.Length ? input.MapFresh[at] : null) + "' (re-generate it, migration design section 6)");
                }
                else
                    res.Info.Add("patch-target map: docs/patch-target-map.tsv equals a fresh generation (" + input.MapCommitted.Length + " lines" + (input.MapInputs != null ? "; " + input.MapInputs : "") + ")");
            }

            // ---------- legacy-pins.tsv
            var bodies = new Dictionary<string, string?>(StringComparer.Ordinal);
            string? BodyOf(string member, out string? err) { err = null; if (!bodies.TryGetValue(member, out var h)) { h = BodyHash(main, ops, member, out err); bodies[member] = h; } else if (h == null) err = "not one method with a body"; return h; }
            var twinRows = new List<(string Part, string Member, string Twin)>();
            var pinRows = new List<(string Kind, string Part, string Member)>();
            line = 0;
            foreach (var c in Rows(input.LegacyPins))
            {
                line++;
                string where = "build/legacy-pins.tsv row " + line;
                if (c.Length < 4 || c.Length > 6) { res.Fail("row", where, "4 columns (kind, part, member, hash) and the optional twin member and note expected, got " + c.Length); continue; }
                if (c[0] != "replica" && c[0] != "relied-on" && c[0] != "twin") { res.Fail("row", where, "kind " + c[0] + " is not replica, relied-on or twin"); continue; }
                if (!folderSet.Contains(c[1])) { res.Fail("row", where, "part " + c[1] + " is no module folder"); continue; }
                pinRows.Add((c[0], c[1], c[2]));
                if (!HexRx.IsMatch(c[3])) { res.Fail("row", where, "hash is not 64 upper-case hex digits"); continue; }
                if (c[0] == "twin" && (c.Length < 5 || c[4].Trim().Length == 0)) { res.Fail("row", where, "a twin row names its twin member"); continue; }
                // M1 B6 fixes round 1 (finding "a row whose twin is its own member passes"): a twin row pins two different bodies
                if (c[0] == "twin" && string.Equals(c[4].Trim(), c[2], StringComparison.Ordinal)) { res.Fail("row", where, "a twin row's twin member " + c[4].Trim() + " is its own member (a twin row pins two different methods)"); continue; }
                if (c[0] == "twin")
                    twinRows.Add((c[1], c[2], c[4].Trim()));
                res.LegacyPins++;
                var h = BodyOf(c[2], out var e);
                if (h == null) { res.Fail("legacy-pin", where, c[2] + ": " + e); continue; }
                if (h != c[3]) { res.Changed++; res.Fail("legacy-pin", where, c[2] + " body hash " + h.Substring(0, 16) + ", pinned " + c[3].Substring(0, 16) + " (changed)"); }
                if (c[0] == "twin")
                {
                    var h2 = BodyOf(c[4], out var e2);
                    if (h2 == null) res.Fail("legacy-pin", where, "twin " + c[4] + ": " + e2);
                    else if (h2 != h) { res.Changed++; res.Fail("legacy-pin", where, "twin " + c[4] + " body hash " + h2.Substring(0, 16) + " differs from " + c[2]); }
                }
            }
            // M1 B6 fixes round 1 (finding "part 13's twin row is required by no correctness gate"; port review 6.7): a built
            // part of RequiredTwins installs its patch method on exactly two targets (build/patch-targets.txt), and
            // build/legacy-pins.tsv has a twin row of that part whose member and twin are those two targets (the row's "|<return>"
            // dropped), so deleting the row, or pointing it at other members, fails the build data
            foreach (var rt in RequiredTwins)
            {
                if (!built.Contains(rt.Part))
                    continue;
                var twinTargets = installs.Where(i => i.Part == rt.Part && i.Method == rt.Method).Select(i => i.Target).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
                if (twinTargets.Count != 2) { res.Fail("legacy-pin", "build/patch-targets.txt", "built part " + rt.Part + " installs " + rt.Method + " on " + twinTargets.Count + " target(s), not the 2 its twin row pins (" + rt.Why + ")"); continue; }
                bool rowFound = twinRows.Any(t => t.Part == rt.Part && new[] { InstallKeyOf(t.Member), InstallKeyOf(t.Twin) }.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(twinTargets, StringComparer.Ordinal));
                if (!rowFound)
                    res.Fail("legacy-pin", "build/legacy-pins.tsv", "built part " + rt.Part + " has no twin row naming the two targets of " + rt.Method + " (" + string.Join(", ", twinTargets) + "): " + rt.Why);
            }
            // M1 B11 fixes round 1: a built part of RequiredPins has exactly one row of each listed kind and member, so dropping a row,
            // changing its kind or pointing it at another member fails the build data (each body hash is checked above)
            foreach (var rp in RequiredPins)
            {
                if (!built.Contains(rp.Part))
                    continue;
                int n = pinRows.Count(p => p.Kind == rp.Kind && p.Part == rp.Part && string.Equals(p.Member, rp.Member, StringComparison.Ordinal));
                if (n != 1)
                    res.Fail("legacy-pin", "build/legacy-pins.tsv", "built part " + rp.Part + " has " + n + " " + rp.Kind + " row(s) of " + rp.Member + ", not 1 (a required pin: " + rp.Why + ")");
            }

            res.Info.Add("installs: " + installs.Count + " rows, " + res.Targets + " targets (typed " + res.Typed + ", dccm " + targetKinds.Values.Count(v => v == "dccm") + ", event " + targetKinds.Values.Count(v => v == "event") + "); dccm-targets rows " + dccmRows.Count + " (resolved targets " + res.Dccm + ")");
        }

        // ------------------------------------------------------------ the Steam worker (M1 B4a; D-M1-06, D-M1-24)
        // build/worker-targets.tsv lists the 17 Harmony targets of part 18's worker code (13 patched in the game process by
        // SteamInviteRuntime.InitializeParent, 4 in the Steam worker process by InitializeWorker), which the worker looks up by
        // string at run time. Each row is resolved here in TwinCells.dll alone (the worker's T(name) = Original.GetType(name),
        // with Original = TwinCells.dll) with the worker's own lookup rules, and checked against the worker DLL:
        //   lookup method        M(type, member): GetMethods(Static|Instance|Public|NonPublic).Single(Name == member and not
        //                        generic): the declared methods of any access plus the inherited non-private instance methods of
        //                        base types in TwinCells.dll; a base type outside TwinCells.dll other than System.Object or
        //                        System.ValueType, or a member named like one of their methods, is not followed (fail closed)
        //   lookup nested:<p>    GetNestedTypes(all).Single(Name.StartsWith(p)), then M(that type, member)
        //   lookup closure:<p>   GetNestedTypes(all).SelectMany(GetMethods(all)).Single(Name.StartsWith(p)) (member '-')
        // The resolved member must equal the key column (the target-key form of build/patch-targets.txt). The patch methods
        // name exactly one method each of the worker's SteamInviteRuntime (Own(name) = GetMethod(name, all)), a transpiler one
        // that returns IEnumerable<CodeInstruction>. A transpiler row names its build/transpilers.tsv slot: a selfAsserted row
        // of part 18 with that transpiler and target, each selfAsserted row named by exactly one worker row (D-M1-24); its sites
        // column is the pattern the transpiler counts, and the count in the target's IL in TwinCells.dll must equal the slot's
        // expected count (the static pattern count of migration design section 3, G-PATCH row: the worker throws on any other count
        // at run time). The worker's own install sites (the SteamInviteRuntime.Patch calls of InitializeParent, InitializeWorker
        // and the InstallSetup both call, read from the worker DLL's IL) must equal the rows of their process in order (type,
        // lookup, member and the four patch methods), and the Harmony id of each process its owner column. The targets patched
        // in the worker process (process worker) have one build/not-installed.tsv row each (part 18, reason process:worker),
        // and every process:worker row names one of them.
        sealed class WRow
        {
            public int Line;
            public string Id = string.Empty, Process = string.Empty, Owner = string.Empty, Slot = string.Empty, Type = string.Empty, Lookup = string.Empty;
            public string Member = string.Empty, Key = string.Empty, Pre = string.Empty, Post = string.Empty, Trans = string.Empty, Final = string.Empty, Sites = string.Empty;
            public string Where => "build/worker-targets.tsv row " + Line.ToString(CultureInfo.InvariantCulture) + " (" + Id + ")";
            public string Site => Type + " " + Lookup + " " + Member + " pre=" + Pre + " post=" + Post + " trans=" + Trans + " final=" + Final;
        }

        internal const string WorkerRuntimeType = "CoopSteamPresenceProposal.SteamInviteRuntime";
        internal const string SteamInvitePart = "18-SteamInvite";
        static readonly Dictionary<string, string> WorkerOwners = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["parent"] = "local.deadcells.steaminvite.parent.1",
            ["worker"] = "local.deadcells.steaminvite.worker.1",
        };
        static readonly Regex WorkerIdRx = new Regex("^(S|W)[1-9][0-9]?$", RegexOptions.CultureInvariant);
        static readonly Regex IdentRx = new Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
        const string WorkerPatchSig = "(HarmonyLib.Harmony,System.Reflection.MethodBase,System.String,System.String,System.String,System.String)";
        const string TranspilerReturn = "System.Collections.Generic.IEnumerable`1<HarmonyLib.CodeInstruction>";
        // the methods System.Object and System.ValueType give every type (GetMethods with Instance|Public|NonPublic)
        static readonly string[] ObjectMethods = { "Equals", "GetHashCode", "GetType", "ToString", "Finalize", "MemberwiseClone" };

        static void CheckWorker(GPatchInput input, GPatchResult res, Meta main, Meta? worker)
        {
            if (input.WorkerTargets == null && worker != null)
                res.Fail("worker", "build/worker-targets.tsv", "missing: the build has TwinCells.SteamWorker.dll, whose string targets this gate resolves from that file");

            var rows = new List<WRow>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int line = 0;
            foreach (var c in Rows(input.WorkerTargets ?? Array.Empty<string>()))
            {
                line++;
                string where = "build/worker-targets.tsv row " + line.ToString(CultureInfo.InvariantCulture);
                if (c.Length != 13 && c.Length != 14) { res.Fail("row", where, "13 columns (id, process, owner, slot, type, lookup, member, key, prefix, postfix, transpiler, finalizer, sites) and an optional note expected, got " + c.Length); continue; }
                var r = new WRow { Line = line, Id = c[0], Process = c[1], Owner = c[2], Slot = c[3], Type = c[4], Lookup = c[5], Member = c[6], Key = c[7], Pre = c[8], Post = c[9], Trans = c[10], Final = c[11], Sites = c[12] };
                var bad = new List<string>();
                if (!WorkerIdRx.IsMatch(r.Id)) bad.Add("id " + r.Id + " is not S<n> or W<n>");
                else if (!ids.Add(r.Id)) bad.Add("duplicate id " + r.Id);
                if (!WorkerOwners.TryGetValue(r.Process, out var owner)) bad.Add("process " + r.Process + " is not parent or worker");
                else
                {
                    if (r.Id.Length > 0 && (r.Id[0] == 'S') != (r.Process == "parent")) bad.Add("an S id is a parent row, a W id a worker row");
                    if (r.Owner != owner) bad.Add("owner " + r.Owner + " is not the " + r.Process + " Harmony id " + owner);
                }
                if (r.Type.Length == 0 || r.Type.IndexOf(' ') >= 0) bad.Add("type '" + r.Type + "' is not a type name");
                bool closure = r.Lookup.StartsWith("closure:", StringComparison.Ordinal);
                if (!(r.Lookup == "method" || (r.Lookup.StartsWith("nested:", StringComparison.Ordinal) && r.Lookup.Length > 7) || (closure && r.Lookup.Length > 8))) bad.Add("lookup " + r.Lookup + " is not method, nested:<prefix> or closure:<prefix>");
                if (closure ? r.Member != "-" : !IdentRx.IsMatch(r.Member)) bad.Add(closure ? "a closure row has member '-'" : "member '" + r.Member + "' is not a method name");
                if (r.Key.IndexOf("::", StringComparison.Ordinal) <= 0 || !r.Key.EndsWith(")", StringComparison.Ordinal)) bad.Add("key " + r.Key + " is not <type>::<method>(<parameters>)");
                foreach (var p in new[] { r.Pre, r.Post, r.Trans, r.Final })
                    if (p != "-" && !IdentRx.IsMatch(p)) bad.Add("patch method '" + p + "' is not '-' or a method name");
                if (r.Pre == "-" && r.Post == "-" && r.Trans == "-" && r.Final == "-") bad.Add("no patch method");
                if ((r.Trans != "-") != (r.Slot != "-") || (r.Trans != "-") != (r.Sites != "-")) bad.Add("a transpiler row names its build/transpilers.tsv slot and its sites pattern, any other row '-' in both");
                else if (r.Slot != "-" && !Positive(r.Slot)) bad.Add("slot " + r.Slot + " is not a positive integer");
                if (bad.Count > 0) { foreach (var b in bad) res.Fail("row", where, b); continue; }
                rows.Add(r);
            }

            res.Worker = rows.Count;
            if (input.WorkerTargets != null && worker == null)
                res.Fail("worker", "TwinCells.SteamWorker.dll", "build/worker-targets.tsv exists but the build has no worker DLL");

            var ops = Ops();
            // ---------- resolution in TwinCells.dll, the patch methods in the worker, the transpiler slots and site counts
            // (the selfAsserted slots and the process:worker rows below are checked with or without a worker)
            var tsel = new Dictionary<int, (string Transpiler, string Target, int Expected, int Line)>();
            int tline = 0;
            foreach (var c in Rows(input.Transpilers))
            {
                tline++;
                if (c.Length >= 7 && c[5] == "selfAsserted" && c[1] == SteamInvitePart && Positive(c[0]) && Positive(c[4]))
                    tsel[int.Parse(c[0], CultureInfo.InvariantCulture)] = (c[2], c[3], int.Parse(c[4], CultureInfo.InvariantCulture), tline);
            }

            var slotUse = new Dictionary<int, int>();
            int resolved = 0, entries = 0;
            foreach (var r in (worker == null ? new List<WRow>() : rows))
            {
                var found = WorkerResolve(main, r, out var err);
                if (err != null || found.Count != 1)
                    res.Fail("worker", r.Where, r.Type + " " + r.Lookup + " " + r.Member + " resolves in TwinCells.dll to " + (err ?? found.Count + " member(s) (" + string.Join(", ", found.Select(f => f.Key)) + ")") + ", not to exactly one");
                else if (found[0].Key != r.Key)
                    res.Fail("worker", r.Where, "resolves to " + found[0].Key + ", the key column says " + r.Key);
                else
                    resolved++;

                foreach (var (kind, name) in new[] { ("prefix", r.Pre), ("postfix", r.Post), ("transpiler", r.Trans), ("finalizer", r.Final) })
                {
                    if (name == "-")
                        continue;
                    entries++;
                    var ms = DeclaredMethods(worker!, WorkerRuntimeType, name);
                    if (ms == null) { res.Fail("worker", r.Where, "type " + WorkerRuntimeType + " is not in TwinCells.SteamWorker.dll"); continue; }
                    if (ms.Count != 1) { res.Fail("worker", r.Where, "the " + kind + " " + name + " names " + ms.Count + " methods of " + WorkerRuntimeType + " (Own(name) needs exactly one)"); continue; }
                    if (kind == "transpiler")
                    {
                        var ret = worker!.R.GetMethodDefinition(ms[0]).DecodeSignature(worker.Sig, null).ReturnType;
                        if (ret != TranspilerReturn) res.Fail("worker", r.Where, "the transpiler " + name + " returns " + ret + ", not " + TranspilerReturn);
                    }
                }

                if (r.Slot == "-")
                    continue;
                int slot = int.Parse(r.Slot, CultureInfo.InvariantCulture);
                slotUse.TryGetValue(slot, out int used);
                slotUse[slot] = used + 1;
                if (!tsel.TryGetValue(slot, out var t)) { res.Fail("transpiler", r.Where, "slot " + slot + " is no selfAsserted build/transpilers.tsv row of " + SteamInvitePart); continue; }
                if (t.Transpiler != "SteamInviteRuntime::" + r.Trans || t.Target != r.Key)
                    res.Fail("transpiler", r.Where, "build/transpilers.tsv slot " + slot + " is " + t.Transpiler + " on " + t.Target + ", not SteamInviteRuntime::" + r.Trans + " on " + r.Key);
                if (found.Count == 1 && err == null)
                {
                    int? n = CountSites(main, ops, found[0].Method, r.Sites, out var serr);
                    if (n == null) res.Fail("worker-sites", r.Where, serr ?? "the sites pattern could not be counted");
                    else if (n.Value != t.Expected) res.Fail("worker-sites", r.Where, "the target's IL in TwinCells.dll has " + n.Value + " site(s) of '" + r.Sites + "', build/transpilers.tsv slot " + slot + " expects " + t.Expected);
                    else res.Info.Add("worker " + r.Id + ": " + r.Trans + " on " + r.Key + ": sites=" + n.Value + "/" + t.Expected + " (slot " + slot + ")");
                }
            }

            // without a worker the slots are counted from the rows' form only (the worker violation above fails the run)
            if (worker == null)
                foreach (var wr in rows.Where(x => x.Slot != "-"))
                {
                    int s = int.Parse(wr.Slot, CultureInfo.InvariantCulture);
                    slotUse.TryGetValue(s, out int u);
                    slotUse[s] = u + 1;
                }

            foreach (var kv in tsel)
            {
                slotUse.TryGetValue(kv.Key, out int n);
                if (n != 1) res.Fail("transpiler", "build/transpilers.tsv row " + kv.Value.Line, "selfAsserted slot " + kv.Key + " is named by " + n + " build/worker-targets.tsv rows, not by exactly one");
            }

            // ---------- the worker's own install sites
            int sitesChecked = 0;
            foreach (var (process, method) in (worker == null ? Array.Empty<(string, string)>() : new[] { ("parent", "InitializeParent"), ("worker", "InitializeWorker") }))
            {
                var bindFields = BindFields(worker!, ops);
                var expected = rows.Where(r => r.Process == process).ToList();
                var sites = new List<string>();
                string? owner = null;
                var errors = new List<string>();
                WorkerSequence(worker!, ops, method, bindFields, sites, errors, ref owner, 0);
                foreach (var e in errors) res.Fail("worker-site", WorkerRuntimeType + "::" + method, e);
                if (owner != WorkerOwners[process]) res.Fail("worker-site", WorkerRuntimeType + "::" + method, "the Harmony id is " + (owner ?? "not found") + ", not " + WorkerOwners[process]);
                for (int i = 0; i < Math.Max(sites.Count, expected.Count); i++)
                {
                    var got = i < sites.Count ? sites[i] : "(none)";
                    var want = i < expected.Count ? expected[i].Site : "(no row)";
                    if (got != want) res.Fail("worker-site", process + " install " + (i + 1).ToString(CultureInfo.InvariantCulture), "the worker patches " + got + ", build/worker-targets.tsv says " + want);
                    else sitesChecked++;
                }
            }

            // ---------- not-installed.tsv: the worker-process targets
            var workerKeys = rows.Where(r => r.Process == "worker").Select(r => r.Key).Distinct().ToList();
            var niKeys = new List<string>();
            line = 0;
            foreach (var c in Rows(input.NotInstalled))
            {
                line++;
                if (c.Length < 3 || c[2] != "process:worker")
                    continue;
                string where = "build/not-installed.tsv row " + line.ToString(CultureInfo.InvariantCulture);
                if (c[0] != SteamInvitePart) { res.Fail("not-installed", where, "process:worker is part " + SteamInvitePart + "'s reason only, not " + c[0] + "'s"); continue; }
                if (!workerKeys.Contains(c[1])) res.Fail("not-installed", where, c[1] + " is no target of a worker-process row of build/worker-targets.tsv");
                niKeys.Add(c[1]);
            }

            foreach (var k in workerKeys)
            {
                int n = niKeys.Count(x => x == k);
                if (n != 1) res.Fail("not-installed", "build/not-installed.tsv", "the worker-process target " + k + " has " + n + " process:worker rows, not one");
            }

            res.Info.Add("worker: " + rows.Count + " targets (parent " + rows.Count(r => r.Process == "parent") + ", worker " + rows.Count(r => r.Process == "worker") + "), resolved " + resolved +
                         "; Harmony entries " + entries + "; selfAsserted transpiler slots " + tsel.Count + "; install sites matched " + sitesChecked + "; process:worker rows " + niKeys.Count);
        }

        /// <summary>The members a build/worker-targets.tsv row names in TwinCells.dll under the worker's lookup rules (header
        /// above): (key in the build/patch-targets.txt form, method).</summary>
        static List<(string Key, MethodDefinitionHandle Method)> WorkerResolve(Meta main, WRow r, out string? error)
        {
            error = null;
            var found = new List<(string, MethodDefinitionHandle)>();
            var typeName = r.Type.Replace('+', '/');
            if (!main.Types.TryGetValue(typeName, out var th)) { error = "type " + r.Type + " is not in TwinCells.dll"; return found; }
            if (r.Lookup == "method")
                return ReflectMethods(main, th, r.Member, out error);
            var td = main.R.GetTypeDefinition(th);
            var prefix = r.Lookup.Substring(r.Lookup.IndexOf(':') + 1);
            var nested = td.GetNestedTypes().Where(h => main.R.GetString(main.R.GetTypeDefinition(h).Name).StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (r.Lookup.StartsWith("nested:", StringComparison.Ordinal))
            {
                if (nested.Count != 1) { error = nested.Count + " nested type(s) of " + r.Type + " start with " + prefix; return found; }
                return ReflectMethods(main, nested[0], r.Member, out error);
            }

            foreach (var nh in td.GetNestedTypes())
            {
                if (!PlainBase(main, nh)) { error = "nested type " + KeySig.DefName(main.R, nh) + " has a base type whose methods are not followed"; return found; }
                foreach (var mh in main.R.GetTypeDefinition(nh).GetMethods())
                {
                    var d = main.R.GetMethodDefinition(mh);
                    if (main.R.GetString(d.Name).StartsWith(prefix, StringComparison.Ordinal))
                        found.Add((KeySig.DefName(main.R, nh) + "::" + main.R.GetString(d.Name) + "(" + Params(main, d) + ")", mh));
                }
            }

            return found;
        }

        // a closure lookup scans the nested types' GetMethods(all), inherited members included: a base type of System.Object,
        // System.ValueType or System.Enum (closure classes, nested structs, nested enums) adds only framework methods, whose
        // names cannot start with "<" + a TwinCells method name; any other base type is not followed (fail closed)
        static bool PlainBase(Meta m, TypeDefinitionHandle h)
        {
            var b = m.R.GetTypeDefinition(h).BaseType;
            if (b.IsNil)
                return true;
            if (b.Kind != HandleKind.TypeReference)
                return false;
            var n = KeySig.RefName(m.R, (TypeReferenceHandle)b);
            return n == "System.Object" || n == "System.ValueType" || n == "System.Enum";
        }

        /// <summary>Type.GetMethods(Static|Instance|Public|NonPublic) filtered by name and "not generic", as the worker's M(t,
        /// name) does: declared methods of any access, then the non-private instance methods of base types in the same DLL;
        /// System.Object / System.ValueType end the walk (a name of one of their methods is refused, fail closed), any other
        /// base type outside the DLL is refused.</summary>
        static List<(string Key, MethodDefinitionHandle Method)> ReflectMethods(Meta m, TypeDefinitionHandle th, string name, out string? error)
        {
            error = null;
            var found = new List<(string, MethodDefinitionHandle)>();
            if (Array.IndexOf(ObjectMethods, name) >= 0) { error = name + " is also a System.Object member name (not followed)"; return found; }
            var cur = th;
            bool declared = true;
            while (true)
            {
                var td = m.R.GetTypeDefinition(cur);
                foreach (var mh in td.GetMethods())
                {
                    var d = m.R.GetMethodDefinition(mh);
                    if (m.R.GetString(d.Name) != name || d.GetGenericParameters().Count > 0)
                        continue;
                    var acc = d.Attributes & System.Reflection.MethodAttributes.MemberAccessMask;
                    if (!declared && (acc == System.Reflection.MethodAttributes.Private || (d.Attributes & System.Reflection.MethodAttributes.Static) != 0))
                        continue;
                    found.Add((KeySig.DefName(m.R, cur) + "::" + name + "(" + Params(m, d) + ")", mh));
                }

                var b = td.BaseType;
                if (b.IsNil)
                    return found;
                if (b.Kind == HandleKind.TypeDefinition) { cur = (TypeDefinitionHandle)b; declared = false; continue; }
                if (b.Kind == HandleKind.TypeReference)
                {
                    var n = KeySig.RefName(m.R, (TypeReferenceHandle)b);
                    if (n == "System.Object" || n == "System.ValueType")
                        return found;
                    error = "base type " + n + " of " + KeySig.DefName(m.R, cur) + " is outside TwinCells.dll (not followed)";
                    return found;
                }

                error = "base type of " + KeySig.DefName(m.R, cur) + " is a " + b.Kind + " (not followed)";
                return found;
            }
        }

        static List<MethodDefinitionHandle>? DeclaredMethods(Meta m, string typeName, string name)
        {
            if (!m.Types.TryGetValue(typeName, out var th))
                return null;
            return m.R.GetTypeDefinition(th).GetMethods().Where(h => m.R.GetString(m.R.GetMethodDefinition(h).Name) == name).ToList();
        }

        static List<Ins>? BodyOf(Meta m, Dictionary<short, System.Reflection.Emit.OpCode> ops, MethodDefinitionHandle mh)
        {
            var d = m.R.GetMethodDefinition(mh);
            if (d.RelativeVirtualAddress == 0)
                return null;
            return Decode(m, m.Pe.GetMethodBody(d.RelativeVirtualAddress).GetILBytes()!, ops);
        }

        static string? Unquote(Ins x) => x.Op == "ldstr" && x.Str != null && x.Str.Length >= 2 ? x.Str.Substring(1, x.Str.Length - 2) : null;

        static bool Calls(Ins x, string owner, string member) => x.Callee != null && x.Callee.Value.Owner == owner && x.Callee.Value.Member == member;

        /// <summary>The count of the sites pattern of a worker-targets.tsv transpiler row in a TwinCells.dll method, mirroring
        /// the transpiler's own match (src.SteamWorker/SteamInviteRuntime.cs): "call:&lt;owner&gt;::&lt;name&gt;[|&lt;name&gt;..]"
        /// (opcode call), "call:&lt;owner&gt;::&lt;name&gt;&lt;&lt;type argument&gt;&gt;" (a call of that generic method
        /// instantiated with exactly that type), "ldtoken:&lt;type&gt;", "ldstr+call:&lt;text&gt;|&lt;owner&gt;::&lt;name&gt;" (that exact
        /// string, which must be followed by that call: the transpiler throws otherwise). Null with an error for anything
        /// else.</summary>
        static int? CountSites(Meta main, Dictionary<short, System.Reflection.Emit.OpCode> ops, MethodDefinitionHandle mh, string pattern, out string? error)
        {
            error = null;
            var ins = BodyOf(main, ops, mh);
            if (ins == null) { error = "the target has no IL body"; return null; }
            int colon = pattern.IndexOf(':');
            if (colon <= 0) { error = "sites pattern '" + pattern + "' has no kind"; return null; }
            var kind = pattern.Substring(0, colon);
            var arg = pattern.Substring(colon + 1);
            int n = 0;
            switch (kind)
            {
                case "call":
                    {
                        int sep = arg.LastIndexOf("::", StringComparison.Ordinal);
                        if (sep <= 0) { error = "call pattern '" + arg + "' is not <owner>::<names>"; return null; }
                        var owner = arg.Substring(0, sep);
                        var spec = arg.Substring(sep + 2);
                        string? typeArg = null;
                        string[] names;
                        int lt = spec.IndexOf('<');
                        if (lt > 0 && spec.EndsWith(">", StringComparison.Ordinal)) { typeArg = spec.Substring(lt + 1, spec.Length - lt - 2); names = new[] { spec.Substring(0, lt) }; }
                        else names = spec.Split('|');
                        foreach (var x in ins)
                        {
                            if (x.Op != "call" || x.Callee == null || x.Callee.Value.Owner != owner || Array.IndexOf(names, x.Callee.Value.Member) < 0)
                                continue;
                            if (typeArg != null)
                            {
                                if (x.Token.Kind != HandleKind.MethodSpecification)
                                    continue;
                                var targs = main.R.GetMethodSpecification((MethodSpecificationHandle)x.Token).DecodeSignature(main.Sig, null);
                                if (targs.Length != 1 || targs[0] != typeArg)
                                    continue;
                            }

                            n++;
                        }

                        return n;
                    }

                case "ldtoken":
                    return ins.Count(x => x.Op == "ldtoken" && x.TypeTok == arg);
                case "ldstr+call":
                    {
                        int bar = arg.LastIndexOf('|');
                        int sep = bar < 0 ? -1 : arg.LastIndexOf("::", StringComparison.Ordinal);
                        if (bar <= 0 || sep <= bar) { error = "ldstr+call pattern '" + arg + "' is not <text>|<owner>::<name>"; return null; }
                        var text = arg.Substring(0, bar);
                        var owner = arg.Substring(bar + 1, sep - bar - 1);
                        var member = arg.Substring(sep + 2);
                        for (int k = 0; k < ins.Count; k++)
                        {
                            if (Unquote(ins[k]) != text)
                                continue;
                            if (k + 1 >= ins.Count || ins[k + 1].Op != "call" || !Calls(ins[k + 1], owner, member)) { error = "the string '" + text + "' at IL_" + ins[k].Offset.ToString("x4", CultureInfo.InvariantCulture) + " is not followed by a call of " + owner + "::" + member + " (the transpiler throws)"; return null; }
                            n++;
                        }

                        return n;
                    }

                default:
                    error = "sites pattern kind '" + kind + "' is not call, ldtoken or ldstr+call";
                    return null;
            }
        }

        static int? LocalIndex(Ins x, string prefix)
        {
            if (!x.Op.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            var rest = x.Op.Substring(prefix.Length);
            if (rest.Length == 2 && rest[0] == '.' && rest[1] >= '0' && rest[1] <= '3')
                return rest[1] - '0';
            if (rest == ".s" || rest.Length == 0)
                return x.Int.HasValue ? (int)x.Int.Value : null;
            return null;
        }

        /// <summary>SteamInviteRuntime.Bind's "ldstr X; call T(string); stsfld F": field F (as Ins.Str prints it) -> type name X.</summary>
        static Dictionary<string, string> BindFields(Meta worker, Dictionary<short, System.Reflection.Emit.OpCode> ops)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var ms = DeclaredMethods(worker, WorkerRuntimeType, "Bind");
            if (ms == null || ms.Count != 1)
                return map;
            var ins = BodyOf(worker, ops, ms[0]);
            if (ins == null)
                return map;
            for (int k = 2; k < ins.Count; k++)
                if (ins[k].Op == "stsfld" && ins[k].Str != null && Calls(ins[k - 1], WorkerRuntimeType, "T") && Unquote(ins[k - 2]) is string t)
                    map[ins[k].Str!] = t;
            return map;
        }

        /// <summary>The type and lookup of the receiver at ins[at] of a worker install (ldsfld of a Bind field, or ldloc of a
        /// local stored from T("X") or from a GetNestedTypes(..) .. Single(x =&gt; x.Name.StartsWith("P")) chain).</summary>
        static (string? Type, string? Lookup) WorkerReceiver(Meta worker, Dictionary<short, System.Reflection.Emit.OpCode> ops, List<Ins> ins, int at, Dictionary<string, string> bindFields, int depth)
        {
            if (at < 0 || depth > 4)
                return (null, null);
            var x = ins[at];
            if (x.Op == "ldsfld" && x.Str != null)
                return bindFields.TryGetValue(x.Str, out var t) ? (t, "method") : (null, null);
            var local = LocalIndex(x, "ldloc");
            if (local == null)
                return (null, null);
            int j = at - 1;
            while (j >= 0 && LocalIndex(ins[j], "stloc") != local)
                j--;
            if (j < 2)
                return (null, null);
            if (Calls(ins[j - 1], WorkerRuntimeType, "T") && Unquote(ins[j - 2]) is string tn)
                return (tn, "method");
            if (!Calls(ins[j - 1], "System.Linq.Enumerable", "Single"))
                return (null, null);
            int g = j - 1;
            while (g >= 0 && !Calls(ins[g], "System.Type", "GetNestedTypes"))
                g--;
            if (g < 2)
                return (null, null);
            bool selectMany = false;
            string? prefix = null;
            for (int k = g + 1; k < j; k++)
            {
                if (Calls(ins[k], "System.Linq.Enumerable", "SelectMany"))
                    selectMany = true;
                if (ins[k].Op == "ldftn" && ins[k].Token.Kind == HandleKind.MethodDefinition)
                {
                    var lambda = BodyOf(worker, ops, (MethodDefinitionHandle)ins[k].Token);
                    if (lambda == null)
                        continue;
                    for (int q = 0; q + 1 < lambda.Count; q++)
                        if (Unquote(lambda[q]) is string p && lambda.Skip(q + 1).Take(3).Any(y => Calls(y, "System.String", "StartsWith")))
                            prefix = p;
                }
            }

            // the receiver of GetNestedTypes(flags): "<receiver>; ldc.i4.s <flags>; callvirt GetNestedTypes"
            var outer = WorkerReceiver(worker, ops, ins, g - 2, bindFields, depth + 1);
            if (outer.Type == null || outer.Lookup != "method" || prefix == null)
                return (null, null);
            return (outer.Type, (selectMany ? "closure:" : "nested:") + prefix);
        }

        /// <summary>The install sites of one worker method in IL order (InstallSetup spliced in where it is called): each
        /// SteamInviteRuntime.Patch(h, target, pre, post, trans, final) call as "type lookup member pre=.. post=.. trans=..
        /// final=..", and the Harmony id the method creates.</summary>
        static void WorkerSequence(Meta worker, Dictionary<short, System.Reflection.Emit.OpCode> ops, string method, Dictionary<string, string> bindFields, List<string> sites, List<string> errors, ref string? owner, int depth)
        {
            var ms = DeclaredMethods(worker, WorkerRuntimeType, method);
            if (ms == null || ms.Count != 1) { errors.Add(WorkerRuntimeType + "::" + method + " is not one method of the worker"); return; }
            var ins = BodyOf(worker, ops, ms[0]);
            if (ins == null) { errors.Add(method + " has no IL body"); return; }
            for (int k = 0; k < ins.Count; k++)
            {
                var x = ins[k];
                if (x.Op == "newobj" && x.Callee != null && x.Callee.Value.Owner == "HarmonyLib.Harmony" && x.Callee.Value.Member == ".ctor" && k >= 1 && Unquote(ins[k - 1]) is string id)
                {
                    if (owner != null && owner != id) errors.Add(method + " creates a second Harmony id " + id);
                    owner = id;
                }

                if (Calls(x, WorkerRuntimeType, "InstallSetup") && depth == 0)
                {
                    string? inner = null;
                    WorkerSequence(worker, ops, "InstallSetup", bindFields, sites, errors, ref inner, depth + 1);
                    if (inner != null) errors.Add("InstallSetup creates its own Harmony id " + inner);
                    continue;
                }

                if (!Calls(x, WorkerRuntimeType, "Patch"))
                    continue;
                if (x.Callee!.Value.Sig != WorkerPatchSig || k < 7) { errors.Add(method + " IL_" + x.Offset.ToString("x4", CultureInfo.InvariantCulture) + ": a Patch call of another shape"); continue; }
                string? S(Ins y) => y.Op == "ldnull" ? "-" : Unquote(y);
                var final = S(ins[k - 1]); var trans = S(ins[k - 2]); var post = S(ins[k - 3]); var pre = S(ins[k - 4]);
                string? member; (string? Type, string? Lookup) recv;
                if (Calls(ins[k - 5], WorkerRuntimeType, "M")) { member = Unquote(ins[k - 6]); recv = WorkerReceiver(worker, ops, ins, k - 7, bindFields, 0); }
                else { member = "-"; recv = WorkerReceiver(worker, ops, ins, k - 5, bindFields, 0); }
                if (final == null || trans == null || post == null || pre == null || member == null || recv.Type == null)
                {
                    errors.Add(method + " IL_" + x.Offset.ToString("x4", CultureInfo.InvariantCulture) + ": the target or a patch method of this Patch call is not a constant form this gate reads");
                    continue;
                }

                sites.Add(recv.Type + " " + recv.Lookup + " " + member + " pre=" + pre + " post=" + post + " trans=" + trans + " final=" + final);
            }
        }

        static HashSet<(string, string)> TranspilerHelpers(string[] lines)
        {
            var set = new HashSet<(string, string)>();
            foreach (var c in Rows(lines))
                if (c.Length >= 7 && c[6] != "-")
                    foreach (var h in c[6].Split(','))
                        set.Add((c[1], h));
            return set;
        }

        static string LastSegment(string typeName)
        {
            int i = Math.Max(typeName.LastIndexOf('.'), typeName.LastIndexOf('/'));
            return i < 0 ? typeName : typeName.Substring(i + 1);
        }

        static bool IsDesignator(string m) => m == "Method" || m == "Ctor" || m == "Getter" || m == "Setter" || m == "Explicit" || m == "Dccm" || m == "Nested" || m == "Event" ||
                                             m == "Prefix" || m == "Postfix" || m == "Finalizer" || m == "Transpiler";

        // ------------------------------------------------------------ M1 B11b: by-name lookups of DCCM members (gap G6-B7-2)
        static readonly Regex NameRowRx = new Regex("^(\\S+::\\S+) \"(.+)\"$", RegexOptions.CultureInvariant);

        /// <summary>The member name of a dccm-targets.txt bind key (T::m or T::m(sig)) or target key (dccm:T::M(sig)).</summary>
        static string DccmRowMember(string key)
        {
            int sep = key.IndexOf("::", StringComparison.Ordinal);
            if (sep < 0)
                return string.Empty;
            var m = key.Substring(sep + 2);
            int open = m.IndexOf('(');
            return open > 0 ? m.Substring(0, open) : m;
        }

        /// <summary>The method names every delegate type declares. A part's GetMethod("Invoke") reads a delegate's Invoke (36 sites
        /// at M1 B11b, each on a Hook_* orig or handler delegate type held in a local), so these names are not checked; a by-name
        /// read of a DCCM type's own Invoke (ModCore.Events.EventCaller`1, IInvokable) would go unnoticed (accepted, reviewed).</summary>
        static readonly string[] DelegateMethodNames = { "Invoke", "BeginInvoke", "EndInvoke" };

        /// <summary>Every name of a field, method or property declared by a type of the given assemblies, with the declaring
        /// types; delegate types (their Invoke, BeginInvoke, EndInvoke, .ctor), the delegate method names on any type and
        /// compiler-made types and members ('&lt;' in the name) are left out.</summary>
        static Dictionary<string, SortedSet<string>> DccmMemberNames(IEnumerable<Meta> order)
        {
            var map = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            foreach (var m in order)
                foreach (var th in m.R.TypeDefinitions)
                {
                    var td = m.R.GetTypeDefinition(th);
                    var tn = KeySig.DefName(m.R, th);
                    if (tn.IndexOf('<') >= 0)
                        continue;
                    if (td.BaseType.Kind == HandleKind.TypeReference && KeySig.RefName(m.R, (TypeReferenceHandle)td.BaseType) == "System.MulticastDelegate")
                        continue;
                    void Add(string n)
                    {
                        if (n.IndexOf('<') >= 0 || Array.IndexOf(DelegateMethodNames, n) >= 0)
                            return;
                        if (!map.TryGetValue(n, out var set))
                            map[n] = set = new SortedSet<string>(StringComparer.Ordinal);
                        set.Add(tn);
                    }

                    foreach (var h in td.GetFields())
                        Add(m.R.GetString(m.R.GetFieldDefinition(h).Name));
                    foreach (var h in td.GetMethods())
                        Add(m.R.GetString(m.R.GetMethodDefinition(h).Name));
                    foreach (var h in td.GetProperties())
                        Add(m.R.GetString(m.R.GetPropertyDefinition(h).Name));
                }

            return map;
        }

        /// <summary>M1 B11b: which ldstr of a part method is a by-name member lookup. An ldstr is one when (a) it is compared with
        /// a MemberInfo's Name (get_Name, the string, String.op_Equality/Equals), or (b) the first call after it (typeof's
        /// GetTypeFromHandle skipped) is a System.Type / TypeInfo / RuntimeReflectionExtensions member lookup (GetField,
        /// GetProperty, GetMethod, GetEvent, GetMember, GetNestedType and their Runtime/Declared forms) or a method of a part type
        /// that forwards an argument to one (an ldarg whose first following call is such a lookup or another forwarding part
        /// method; OptCore.Field, OptCore.Method, ProxyGetter and the like).</summary>
        sealed class LookupScan
        {
            static readonly HashSet<string> Members = new HashSet<string>(StringComparer.Ordinal)
            {
                "GetField", "GetProperty", "GetMethod", "GetEvent", "GetMember", "GetNestedType", "GetRuntimeField", "GetRuntimeProperty", "GetRuntimeMethod",
                "GetRuntimeEvent", "GetDeclaredField", "GetDeclaredProperty", "GetDeclaredMethod", "GetDeclaredEvent", "GetDeclaredNestedType",
            };
            static readonly HashSet<string> Owners = new HashSet<string>(StringComparer.Ordinal)
            {
                "System.Type", "System.Reflection.TypeInfo", "System.Reflection.RuntimeReflectionExtensions", "System.Reflection.IntrospectionExtensions",
            };

            readonly Meta _main;
            readonly Dictionary<short, System.Reflection.Emit.OpCode> _ops;
            readonly Func<string, string?> _partOf;
            readonly Dictionary<MethodDefinitionHandle, bool> _forwards = new Dictionary<MethodDefinitionHandle, bool>();

            public LookupScan(Meta main, Dictionary<short, System.Reflection.Emit.OpCode> ops, Func<string, string?> partOf)
            {
                _main = main;
                _ops = ops;
                _partOf = partOf;
            }

            static bool IsLookup(Ins x) => x.Callee != null && Owners.Contains(x.Callee.Value.Owner) && Members.Contains(x.Callee.Value.Member);
            static bool IsTypeOf(Ins x) => x.Callee != null && x.Callee.Value.Owner == "System.Type" && x.Callee.Value.Member == "GetTypeFromHandle";
            // argument building between the string and its consumer: typeof (GetTypeFromHandle) and an empty params array
            // (Array.Empty<T>, the compiler's form of a params Type[] without elements)
            static bool IsArgument(Ins x) => IsTypeOf(x) || x.Callee != null && x.Callee.Value.Owner == "System.Array" && x.Callee.Value.Member == "Empty";

            MethodDefinitionHandle DefOf(EntityHandle h) => h.Kind == HandleKind.MethodDefinition ? (MethodDefinitionHandle)h
                : h.Kind == HandleKind.MethodSpecification ? DefOf(_main.R.GetMethodSpecification((MethodSpecificationHandle)h).Method) : default;

            /// <summary>The use of the ldstr at k: "MemberInfo.Name ==", "System.Type::GetField", "helper T::M", or null.</summary>
            public string? Use(List<Ins> ins, int k)
            {
                if (k > 0 && k + 1 < ins.Count && ins[k - 1].Callee?.Member == "get_Name" && ins[k + 1].Callee is { } c && c.Owner == "System.String" && (c.Member == "op_Equality" || c.Member == "Equals"))
                    return "MemberInfo.Name ==";
                return NextCall(ins, k);
            }

            /// <summary>The receiver of a lookup whose string at k follows a typeof right away (ldtoken T, GetTypeFromHandle, the
            /// string: typeof(T).GetField("x"), Helper(typeof(T), "x", ..)), else null (a Type held in a local, field or argument).</summary>
            public static string? TypeOfReceiver(List<Ins> ins, int k) =>
                k >= 2 && IsTypeOf(ins[k - 1]) && ins[k - 2].Op == "ldtoken" && ins[k - 2].TypeTok != null ? ins[k - 2].TypeTok : null;

            string? NextCall(List<Ins> ins, int k)
            {
                for (int j = k + 1; j < ins.Count; j++)
                {
                    var x = ins[j];
                    if (x.Callee == null || IsArgument(x))
                        continue;
                    if (IsLookup(x))
                        return x.Callee.Value.Owner + "::" + x.Callee.Value.Member;
                    var d = DefOf(x.Token);
                    if (!d.IsNil && _partOf(x.Callee.Value.Owner) != null && Forwards(d))
                        return "helper " + x.Callee.Value.Owner + "::" + x.Callee.Value.Member;
                    return null;
                }

                return null;
            }

            bool Forwards(MethodDefinitionHandle h)
            {
                if (_forwards.TryGetValue(h, out var f))
                    return f;
                _forwards[h] = false;   // a cycle forwards nothing
                var md = _main.R.GetMethodDefinition(h);
                if (md.RelativeVirtualAddress == 0)
                    return false;
                var il = _main.Pe.GetMethodBody(md.RelativeVirtualAddress).GetILBytes();
                if (il == null)
                    return false;
                var ins = Decode(_main, il, _ops);
                for (int k = 0; k < ins.Count; k++)
                    if (ins[k].Op.StartsWith("ldarg", StringComparison.Ordinal) && NextCall(ins, k) != null)
                        return _forwards[h] = true;
                return false;
            }
        }

        // ------------------------------------------------------------ IL decoding
        internal sealed class Ins
        {
            public string Op = string.Empty;
            public int Offset;
            public int Size;
            public long? Int;
            public string? Str;
            public string? TypeTok;
            public (string Owner, string Member, string Sig)? Callee;
            public bool FieldLoad;
            public int[]? Targets;   // branch targets (offsets)
            public EntityHandle Token;   // M1 B4a: the metadata token operand (nil for other operands)
        }

        static Dictionary<short, System.Reflection.Emit.OpCode>? s_ops;

        static Dictionary<short, System.Reflection.Emit.OpCode> Ops()
        {
            if (s_ops != null)
                return s_ops;
            var d = new Dictionary<short, System.Reflection.Emit.OpCode>();
            foreach (var f in typeof(System.Reflection.Emit.OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                if (f.GetValue(null) is System.Reflection.Emit.OpCode op)
                    d[op.Value] = op;
            return s_ops = d;
        }

        static string TypeOfToken(Meta m, EntityHandle h) => h.Kind switch
        {
            HandleKind.TypeDefinition => KeySig.DefName(m.R, (TypeDefinitionHandle)h),
            HandleKind.TypeReference => KeySig.RefName(m.R, (TypeReferenceHandle)h),
            HandleKind.TypeSpecification => m.R.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(m.Sig, null),
            _ => h.Kind.ToString(),
        };

        static (string, string, string)? CalleeOf(Meta m, EntityHandle h)
        {
            switch (h.Kind)
            {
                case HandleKind.MethodDefinition:
                    {
                        var d = m.R.GetMethodDefinition((MethodDefinitionHandle)h);
                        return (KeySig.DefName(m.R, d.GetDeclaringType()), m.R.GetString(d.Name), "(" + Params(m, d) + ")");
                    }
                case HandleKind.MemberReference:
                    {
                        var r = m.R.GetMemberReference((MemberReferenceHandle)h);
                        if (r.GetKind() != MemberReferenceKind.Method)
                            return null;
                        var s = r.DecodeMethodSignature(m.Sig, null);
                        return (TypeOfToken(m, r.Parent), m.R.GetString(r.Name), "(" + string.Join(",", s.ParameterTypes) + ")");
                    }
                case HandleKind.MethodSpecification:
                    return CalleeOf(m, m.R.GetMethodSpecification((MethodSpecificationHandle)h).Method);
                default:
                    return null;
            }
        }

        static List<Ins> Decode(Meta m, byte[] il, Dictionary<short, System.Reflection.Emit.OpCode> ops)
        {
            var list = new List<Ins>();
            int i = 0;
            while (i < il.Length)
            {
                int start = i;
                short v = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                i += il[i] == 0xFE ? 2 : 1;
                if (!ops.TryGetValue(v, out var op))
                    throw new BadImageFormatException("unknown IL opcode 0x" + ((ushort)v).ToString("X", CultureInfo.InvariantCulture));
                var x = new Ins { Op = op.Name ?? "?", Offset = start };
                switch (op.OperandType)
                {
                    case System.Reflection.Emit.OperandType.InlineNone:
                        if (x.Op.StartsWith("ldc.i4.", StringComparison.Ordinal))
                            x.Int = x.Op == "ldc.i4.m1" || x.Op == "ldc.i4.M1" ? -1 : long.Parse(x.Op.Substring(7), CultureInfo.InvariantCulture);
                        break;
                    case System.Reflection.Emit.OperandType.ShortInlineBrTarget: x.Targets = new[] { i + 1 + (sbyte)il[i] }; i += 1; break;
                    case System.Reflection.Emit.OperandType.InlineBrTarget: x.Targets = new[] { i + 4 + BitConverter.ToInt32(il, i) }; i += 4; break;
                    case System.Reflection.Emit.OperandType.ShortInlineI: x.Int = x.Op == "ldc.i4.s" ? (sbyte)il[i] : il[i]; i += 1; break;
                    case System.Reflection.Emit.OperandType.ShortInlineVar: x.Int = il[i]; i += 1; break;
                    case System.Reflection.Emit.OperandType.InlineVar: x.Int = BitConverter.ToUInt16(il, i); i += 2; break;
                    case System.Reflection.Emit.OperandType.InlineI: x.Int = BitConverter.ToInt32(il, i); i += 4; break;
                    case System.Reflection.Emit.OperandType.InlineI8: x.Int = BitConverter.ToInt64(il, i); i += 8; break;
                    case System.Reflection.Emit.OperandType.ShortInlineR: x.Str = BitConverter.ToSingle(il, i).ToString("R", CultureInfo.InvariantCulture); i += 4; break;
                    case System.Reflection.Emit.OperandType.InlineR: x.Str = BitConverter.ToDouble(il, i).ToString("R", CultureInfo.InvariantCulture); i += 8; break;
                    case System.Reflection.Emit.OperandType.InlineString:
                        x.Str = "\"" + m.R.GetUserString(MetadataTokens.UserStringHandle(BitConverter.ToInt32(il, i) & 0xFFFFFF)) + "\"";
                        i += 4;
                        break;
                    case System.Reflection.Emit.OperandType.InlineSwitch:
                        {
                            int n = BitConverter.ToInt32(il, i);
                            i += 4;
                            int bas = i + 4 * n;
                            x.Targets = new int[n];
                            for (int k = 0; k < n; k++) { x.Targets[k] = bas + BitConverter.ToInt32(il, i); i += 4; }
                            break;
                        }

                    default:
                        {
                            var h = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i));
                            i += 4;
                            x.Token = h;
                            if (op.OperandType == System.Reflection.Emit.OperandType.InlineMethod)
                            {
                                x.Callee = CalleeOf(m, h);
                                x.Str = x.Callee == null ? h.Kind.ToString() : x.Callee.Value.Item1 + "::" + x.Callee.Value.Item2 + x.Callee.Value.Item3;
                            }
                            else if (op.OperandType == System.Reflection.Emit.OperandType.InlineField)
                            {
                                x.FieldLoad = x.Op == "ldsfld" || x.Op == "ldfld";
                                x.Str = FieldName(m, h);
                            }
                            else if (op.OperandType == System.Reflection.Emit.OperandType.InlineType || op.OperandType == System.Reflection.Emit.OperandType.InlineTok)
                            {
                                x.TypeTok = h.Kind == HandleKind.TypeDefinition || h.Kind == HandleKind.TypeReference || h.Kind == HandleKind.TypeSpecification ? TypeOfToken(m, h) : null;
                                x.Str = x.TypeTok ?? (h.Kind == HandleKind.MemberReference || h.Kind == HandleKind.MethodDefinition ? CalleeOf(m, h)?.ToString() ?? FieldName(m, h) : FieldName(m, h));
                            }
                            else
                                x.Str = "sig";
                            break;
                        }
                }

                x.Size = i - start;
                list.Add(x);
            }

            return list;
        }

        static string FieldName(Meta m, EntityHandle h)
        {
            if (h.Kind == HandleKind.FieldDefinition)
            {
                var f = m.R.GetFieldDefinition((FieldDefinitionHandle)h);
                return KeySig.DefName(m.R, f.GetDeclaringType()) + "::" + m.R.GetString(f.Name) + ":" + f.DecodeSignature(m.Sig, null);
            }

            if (h.Kind == HandleKind.MemberReference)
            {
                var r = m.R.GetMemberReference((MemberReferenceHandle)h);
                return TypeOfToken(m, r.Parent) + "::" + m.R.GetString(r.Name) + (r.GetKind() == MemberReferenceKind.Field ? ":" + r.DecodeFieldSignature(m.Sig, null) : "");
            }

            return h.Kind.ToString();
        }

        // gap G-B3-9, DLL half: HookHub.Method(typeof(T), "M") / HookHub.Ctor(typeof(T)) with an empty Type[] right before
        // the call: the name (the constructors) of T must be unique among its declared members of any access
        static void NameOnly(GPatchResult res, Resolver resolver, List<Ins> ins, int k, string member, string where)
        {
            int j = k - 1;
            bool empty = false;
            if (j >= 0 && ins[j].Callee != null && ins[j].Callee!.Value.Owner == "System.Array" && ins[j].Callee!.Value.Member == "Empty")
                empty = true;
            else if (j >= 1 && ins[j].Op == "newarr" && ins[j].TypeTok == "System.Type" && ins[j - 1].Int == 0 && ins[j - 1].Op.StartsWith("ldc.i4", StringComparison.Ordinal))
            {
                empty = true;
                j--;
            }
            else if (j >= 0 && ins[j].Op == "ldsfld" && ins[j].Str != null && ins[j].Str!.StartsWith("System.Type::EmptyTypes", StringComparison.Ordinal))
                empty = true;
            if (!empty)
                return;
            j--;
            string? name = null;
            if (member == "Method")
            {
                if (j < 0 || ins[j].Op != "ldstr")
                    return;   // a helper parameter or a local: the parts pass expanded it
                name = ins[j].Str!.Substring(1, ins[j].Str!.Length - 2);
                j--;
            }

            if (j < 1 || ins[j].Callee == null || ins[j].Callee!.Value.Member != "GetTypeFromHandle" || ins[j - 1].Op != "ldtoken" || ins[j - 1].TypeTok == null)
                return;
            var type = ins[j - 1].TypeTok!;
            res.NameOnly++;
            var key = type + "::" + (name ?? ".ctor") + "(*)";
            var found = resolver.Resolve(key, out var err);
            if (err != null || found.Count != 1)
                res.Fail("name-only", where, "HookHub." + member + "(typeof(" + type + ")" + (name == null ? "" : ", \"" + name + "\"") + ") names " + (err ?? found.Count + " declared " + (name == null ? "constructors" : "methods") + " of any access") +
                                             ", not exactly one (pass the argument types; typeof(void) names the parameterless overload)");
        }

        // a designator argument loaded straight from a field (the value right before the call or before its last argument)
        static bool FieldFed(List<Ins> ins, int k, string member)
        {
            int args = member switch { "Method" => 3, "Ctor" => 2, "Getter" or "Setter" or "Nested" or "Event" => 2, "Explicit" => 3, "Dccm" => 3, _ => 5 };
            // walk back over simple single-push instructions (ldtoken+GetTypeFromHandle, ldstr, ldc, ldnull, ldarg, ldloc, ldsfld,
            // ldfld) as far as the argument count; stop at anything else (arrays, calls): those are not decided here
            int j = k - 1, seen = 0;
            while (j >= 0 && seen < args)
            {
                var x = ins[j];
                if (x.FieldLoad)
                {
                    // `ldsfld System.Type::EmptyTypes` is a constant empty Type[] (as in SRC); every other field is no D-M1-23 form
                    if (x.Str != null && x.Str.StartsWith("System.Type::EmptyTypes", StringComparison.Ordinal))
                        return false;
                    return true;
                }

                if (x.Callee != null && x.Callee.Value.Member == "GetTypeFromHandle" && j >= 1 && ins[j - 1].Op == "ldtoken") { j -= 2; seen++; continue; }
                // an empty params array (Array.Empty<T>() or "ldc.i4.0; newarr T")
                if (x.Callee != null && x.Callee.Value.Owner == "System.Array" && x.Callee.Value.Member == "Empty") { j--; seen++; continue; }
                if (x.Op == "newarr" && j >= 1 && ins[j - 1].Op.StartsWith("ldc.i4", StringComparison.Ordinal) && ins[j - 1].Int == 0) { j -= 2; seen++; continue; }
                if (x.Op == "ldstr" || x.Op == "ldnull" || x.Op.StartsWith("ldc.", StringComparison.Ordinal) || x.Op.StartsWith("ldarg", StringComparison.Ordinal) || x.Op.StartsWith("ldloc", StringComparison.Ordinal)) { j--; seen++; continue; }
                return false;
            }

            return false;
        }

        // the slot's method starts with "ldc.i4 <slot>; call PatchCounters::Hit"
        static void CounterInIl(GPatchResult res, Meta main, Dictionary<short, System.Reflection.Emit.OpCode> ops, int slot, string method, bool multi, int targets)
        {
            int sep = method.LastIndexOf("::", StringComparison.Ordinal);
            var typeName = method.Substring(0, sep);
            var name = method.Substring(sep + 2);
            if (!main.Types.TryGetValue(typeName, out var th)) { res.Fail("counter", method, "slot " + slot + ": type " + typeName + " is not in TwinCells.dll"); return; }
            var ms = main.R.GetTypeDefinition(th).GetMethods().Where(h => main.R.GetString(main.R.GetMethodDefinition(h).Name) == name).ToList();
            if (ms.Count != 1) { res.Fail("counter", method, "slot " + slot + ": " + ms.Count + " methods of that name, not one"); return; }
            var d = main.R.GetMethodDefinition(ms[0]);
            if (d.RelativeVirtualAddress == 0) { res.Fail("counter", method, "slot " + slot + ": the method has no body"); return; }
            var ins = Decode(main, main.Pe.GetMethodBody(d.RelativeVirtualAddress).GetILBytes()!, ops);
            // M1 B9a: the counter may follow the compiler's closure prologue (ClosurePrologue), which comes before the first statement
            ins = ins.Skip(ClosurePrologue(ins, typeName)).ToList();
            var parameters = d.GetParameters().Select(h => main.R.GetParameter(h)).Where(p => p.SequenceNumber > 0).ToList();
            if (CounterLength(ins, slot) != (multi ? 3 : 2) || (multi && VarSlot(ins[1], "ldarg") != parameters.Count - 1))
                res.Fail("counter", method, "slot " + slot + ": the IL does not start with PatchCounters.Hit(" + slot + (multi ? ", __tcCounterSub" : "") + ") (first: " + string.Join("; ", ins.Take(3).Select(x => x.Op + " " + (x.Int?.ToString(CultureInfo.InvariantCulture) ?? x.Str))) + ")");
            if (!multi)
                return;

            var sig = d.DecodeSignature(main.Sig, null);
            if (parameters.Count == 0 || sig.ParameterTypes.Last() != "System.Int32")
            {
                res.Fail("counter", method, "the shared body must take an optional int __tcCounterSub = 0");
                return;
            }
            var subParam = parameters[parameters.Count - 1];
            var defaultSub = subParam.GetDefaultValue();
            if ((d.Attributes & MethodAttributes.Static) == 0 ||
                main.R.GetString(subParam.Name) != "__tcCounterSub" || (subParam.Attributes & ParameterAttributes.Optional) == 0 ||
                defaultSub.IsNil || main.R.GetConstant(defaultSub).TypeCode != ConstantTypeCode.Int32 ||
                main.R.GetBlobReader(main.R.GetConstant(defaultSub).Value).ReadInt32() != 0)
            {
                res.Fail("counter", method, "the shared body must take an optional int __tcCounterSub = 0");
                return;
            }

            for (int sub = 1; sub <= targets; sub++)
            {
                string entry = "__tcCounter_" + name + "_" + sub.ToString(CultureInfo.InvariantCulture);
                var entries = DeclaredMethods(main, typeName, entry)!;
                if (entries.Count != 1)
                {
                    res.Fail("counter", method, "sub-slot " + sub + ": " + entries.Count + " methods named " + entry + ", not one");
                    continue;
                }
                var e = main.R.GetMethodDefinition(entries[0]);
                var esig = e.DecodeSignature(main.Sig, null);
                var eparams = e.GetParameters().Select(h => main.R.GetParameter(h)).Where(p => p.SequenceNumber > 0).ToList();
                var expected = parameters.Take(parameters.Count - 1).Select(p => (main.R.GetString(p.Name), p.Attributes));
                if ((e.Attributes & MethodAttributes.Static) == 0 || esig.ReturnType != sig.ReturnType ||
                    !esig.ParameterTypes.SequenceEqual(sig.ParameterTypes.Take(parameters.Count - 1)) ||
                    !eparams.Select(p => (main.R.GetString(p.Name), p.Attributes)).SequenceEqual(expected) ||
                    eparams.Any(p => main.R.GetString(p.Name) == "__originalMethod"))
                {
                    res.Fail("counter", method, "sub-slot " + sub + ": " + entry + " has the wrong Harmony signature");
                    continue;
                }
                var code = BodyOf(main, ops, entries[0]);
                int n = eparams.Count;
                if (code == null || code.Count != n + 3 || Enumerable.Range(0, n).Any(i => VarSlot(code[i], "ldarg") != i) ||
                    !code[n].Op.StartsWith("ldc.i4", StringComparison.Ordinal) || code[n].Int != sub ||
                    code[n + 1].Op != "call" || code[n + 1].Token != (EntityHandle)ms[0] || code[n + 2].Op != "ret" ||
                    main.Pe.GetMethodBody(e.RelativeVirtualAddress).ExceptionRegions.Length != 0)
                    res.Fail("counter", method, "sub-slot " + sub + ": " + entry + " must forward its arguments and the constant sub-slot to the shared body");
            }
        }

        /// <summary>M1 B9a (gate false reject first met in parts 16 and 17; the same rule as ILParity.cs ClosurePrologue): the number
        /// of leading instructions that are exactly the compiler's closure prologue of a method whose parameters a lambda captures,
        /// which the C# compiler emits before the method's first statement (where the parts pass puts the counter): `newobj
        /// &lt;Type&gt;/&lt;&gt;c__DisplayClass...::.ctor()` of a display class nested directly in the method's own type, `stloc` of
        /// it, then for each captured parameter `ldloc` of that local, `ldarg` (each parameter once) and `stfld` of a field of that
        /// display class; or, when the compiler keeps the display class on the stack (used once), `newobj` and for each captured
        /// parameter `dup`, `ldarg`, `stfld`. 0 when the method does not start so (the counter must then be the first instruction).</summary>
        internal static int ClosurePrologue(List<Ins> ins, string typeName)
        {
            // M1 B10a (the same rule as ILParity.cs StructClosurePrologue; first met in part 19, CoopSyncFixes.ReadConnectionId): a
            // local function's display class is a struct in a local: `(ldloca L; ldarg n; stfld DC::f)+` over one local L, each
            // parameter once, every field of one display struct DC nested directly in the method's own type
            if (ins.Count > 0 && (ins[0].Op == "ldloca" || ins[0].Op == "ldloca.s"))
            {
                var sl = ins[0].Int;
                var sprefix = typeName + "/<>c__DisplayClass";
                string? sdc = null;
                var sseen = new HashSet<long>();
                int k = 0;
                while (k + 2 < ins.Count && (ins[k].Op == "ldloca" || ins[k].Op == "ldloca.s") && ins[k].Int == sl)
                {
                    var arg = VarSlot(ins[k + 1], "ldarg");
                    var s = ins[k + 2];
                    int sep = s.Op == "stfld" && s.Str != null ? s.Str.IndexOf("::", StringComparison.Ordinal) : -1;
                    if (arg == null || !sseen.Add(arg.Value) || sep < 0)
                        return 0;
                    var owner = s.Str!.Substring(0, sep);
                    if (!owner.StartsWith(sprefix, StringComparison.Ordinal) || owner.IndexOf('/', sprefix.Length) >= 0 || (sdc != null && owner != sdc))
                        return 0;
                    sdc = owner;
                    k += 3;
                }

                return k;
            }

            var ctor = ins.Count < 2 || ins[0].Op != "newobj" ? null : ins[0].Callee;
            if (ctor == null || ctor.Value.Member != ".ctor" || ctor.Value.Sig != "()")
                return 0;
            var dc = ctor.Value.Owner;
            var prefix = typeName + "/<>c__DisplayClass";
            if (!dc.StartsWith(prefix, StringComparison.Ordinal) || dc.IndexOf('/', prefix.Length) >= 0)
                return 0;
            // two shapes: the display class in a local (stloc; then ldloc, ldarg, stfld per parameter) or, used once, on the stack
            // (dup, ldarg, stfld per parameter; the object stays on the stack across the first statement)
            var local = VarSlot(ins[1], "stloc");
            int i = local == null ? 1 : 2;
            var seen = new HashSet<long>();
            while (i + 2 < ins.Count && (local == null ? ins[i].Op == "dup" : VarSlot(ins[i], "ldloc") == local))
            {
                var arg = VarSlot(ins[i + 1], "ldarg");
                var s = ins[i + 2];
                if (arg == null || !seen.Add(arg.Value) || s.Op != "stfld" || s.Str == null || !s.Str.StartsWith(dc + "::", StringComparison.Ordinal))
                    return 0;
                i += 3;
            }

            return i;
        }

        // the variable index of ldloc/stloc/ldarg in its short (".0"-".3"), ".s" or long form; null for any other instruction
        static long? VarSlot(Ins x, string op)
        {
            if (x.Op.Length == op.Length + 2 && x.Op.StartsWith(op + ".", StringComparison.Ordinal) && x.Op[op.Length + 1] >= '0' && x.Op[op.Length + 1] <= '3')
                return x.Op[op.Length + 1] - '0';
            return x.Op == op + ".s" || x.Op == op ? x.Int : null;
        }

        static bool IsHit(Ins x) => x.Callee != null && x.Callee.Value.Owner == "TwinCells.Platform.PatchCounters" && x.Callee.Value.Member == "Hit";

        // The length of a leading counter, with the optional sub-slot argument. 0 = none (slot null: any).
        internal static int CounterLength(List<Ins> ins, int? slot)
        {
            if (ins.Count < 2 || !ins[0].Op.StartsWith("ldc.i4", StringComparison.Ordinal) || (slot != null && ins[0].Int != slot))
                return 0;
            if (IsHit(ins[1]) && ins[1].Callee!.Value.Sig == "(System.Int32)")
                return 2;
            if (ins.Count >= 3 && ins[1].Op.StartsWith("ldarg", StringComparison.Ordinal) && IsHit(ins[2]) && ins[2].Callee!.Value.Sig == "(System.Int32,System.Int32)")
                return 3;
            return 0;
        }

        /// <summary>The body hash of a legacy pin (header): member = "Type::Name|Sig" as ILTool prints it ("Ret(p,..)").</summary>
        static string? BodyHash(Meta main, Dictionary<short, System.Reflection.Emit.OpCode> ops, string member, out string? error)
        {
            error = null;
            int sep = member.IndexOf("::", StringComparison.Ordinal);
            int bar = member.IndexOf('|', Math.Max(sep, 0));
            if (sep <= 0 || bar <= sep) { error = "not Type::Name|Sig"; return null; }
            var typeName = member.Substring(0, sep);
            var name = member.Substring(sep + 2, bar - sep - 2);
            var sig = member.Substring(bar + 1);
            if (!main.Types.TryGetValue(typeName, out var th)) { error = "type not in TwinCells.dll"; return null; }
            var ilSig = new IlNameSig();
            var hits = new List<MethodDefinition>();
            foreach (var mh in main.R.GetTypeDefinition(th).GetMethods())
            {
                var d = main.R.GetMethodDefinition(mh);
                if (main.R.GetString(d.Name) != name)
                    continue;
                var s = d.DecodeSignature(ilSig, null);
                var key = s.ReturnType + "(" + string.Join(",", s.ParameterTypes) + ")" + (s.GenericParameterCount > 0 ? "`" + s.GenericParameterCount.ToString(CultureInfo.InvariantCulture) : "");
                if (key == sig)
                    hits.Add(d);
            }

            if (hits.Count != 1 || hits[0].RelativeVirtualAddress == 0) { error = hits.Count + " method(s) with that signature and a body, not one"; return null; }
            var body = main.Pe.GetMethodBody(hits[0].RelativeVirtualAddress);
            var ins = Decode(main, body.GetILBytes()!, ops);
            int skip = CounterLength(ins, null);
            var index = new Dictionary<int, int>();
            for (int k = skip; k < ins.Count; k++)
                index[ins[k].Offset] = k - skip;
            int end = ins.Count - skip;
            string Idx(int offset) => index.TryGetValue(offset, out var n) ? "@" + n.ToString(CultureInfo.InvariantCulture) : offset >= (ins.Count > 0 ? ins[ins.Count - 1].Offset + ins[ins.Count - 1].Size : 0) ? "@" + end.ToString(CultureInfo.InvariantCulture) : "@?" + offset.ToString(CultureInfo.InvariantCulture);
            var lines = new List<string>();
            for (int k = skip; k < ins.Count; k++)
            {
                var x = ins[k];
                string operand = x.Targets != null ? string.Join(",", x.Targets.Select(Idx)) : x.Str ?? x.Int?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                lines.Add(x.Op + (operand.Length > 0 ? " " + operand : string.Empty));
            }

            foreach (var e in body.ExceptionRegions)
                lines.Add("eh " + e.Kind + " try=" + Idx(e.TryOffset) + ".." + Idx(e.TryOffset + e.TryLength) + " h=" + Idx(e.HandlerOffset) + ".." + Idx(e.HandlerOffset + e.HandlerLength) +
                          (e.CatchType.IsNil ? string.Empty : " " + TypeOfToken(main, e.CatchType)) + (e.Kind == ExceptionRegionKind.Filter ? " filter=" + Idx(e.FilterOffset) : string.Empty));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
        }

        /// <summary>The body hash of every method of a type in a DLL (for writing legacy-pins.tsv rows; G-PATCH.ps1
        /// -PinHash).</summary>
        public static string PinHash(string dll, string member)
        {
            using var m = new Meta(dll);
            var h = BodyHash(m, Ops(), member, out var err);
            return h ?? throw new InvalidOperationException(member + ": " + err);
        }
    }
}
