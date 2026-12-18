// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 build pass over parts/ (migration design 1.8 items 2-4; decisions D-M1-03, D-M1-04, D-M1-22, D-M1-23).
// build/build.ps1 loads this file with Add-Type (like build/gates/ProxyRefs.cs); tests/offline/Run-OfflineTests.ps1
// compiles it into the parts-pass test assembly. Every entry point is a pure function of its arguments: no static
// mutable state, no clock, no file system, so two builds in one process give the same bytes (gate G1c).
//
// What the pass does, on the syntax trees and the semantic model of the whole compilation, before emit:
//   1. Rejects direct patch plumbing in parts/ (M1 B1 review round 3: allow lists, not deny lists). A type of a guarded
//      namespace or assembly (HarmonyLib, MonoMod; 0Harmony, MonoMod.*) or a restricted type of an otherwise open library
//      (review round 4: ModCore.Modules.HashlinkHooks and NativeHooks, HaxeProxy.Runtime.Internals.HaxeProxyHelper, and
//      the types nested in them: the native install routes the B1 round-4 scan of the compile references found besides
//      HarmonyLib, MonoMod and the GameProxy Hook_* events) may be used only when build/partspass-rules.tsv lists it
//      (guarded-type: the types Alpha2 parts use, SRC-justified), and a member of a type with guarded-member rows only when
//      listed (HarmonyLib.Harmony: the constructor, GetPatchInfo, GetAllPatchedMethods and Id; ReversePatch is a deny-list
//      row since review round 5;
//      HashlinkHooks: Instance; HaxeProxyHelper: GetProxy); so Harmony.Patch/Unpatch*/PatchAll, PatchProcessor,
//      MonoMod.RuntimeDetour, MonoMod.Core (DetourFactory, PlatformTriple, ...), HarmonyLib.Public.Patching,
//      HashlinkHooks.CreateHook, NativeHooks and HaxeProxyHelper.AddHook/RemoveHook fail by construction. A HookHub
//      method may be called only when build/hookhub-api.tsv lists it (HookHub.Add<T> and Setter are not listed; round-3
//      finding "HookHub methods other than Patch/AddEvent ... are silently ignored"), and no other HookHub symbol (a field,
//      property or event, a nested type or its members; review round 4) may be named. Any reference to
//      TwinCells.Platform.PatchCounters fails (review round 4: the build inserts every counter). Also rejected:
//      EventInfo.AddEventHandler/RemoveEventHandler, += / -= / add_ / remove_ on an event of a GameProxy `Hook_*` type; a
//      HookHub method or an EventInfo handler method used other than by a direct call (method group, delegate);
//      `dynamic` (the type, or dynamic dispatch: a dynamic call, member access, indexer or object creation; a statically
//      bound call that merely returns dynamic, such as GameProxy's ArrayObj.getDyn used with is/as, is fine). Parts install
//      through TwinCells.Platform.HookHub only, by direct calls the pass can read.
//      The deny list (M1 decision D-M1-30, B1 review round 5): deliberate-evasion constructs are not analysed deeply but
//      banned wholesale by the reviewed rows of build/deny-list.tsv (id, scope, construct, reason; class DenyList below);
//      the scope-"parts" rows fail the build when parts/ uses: System.Runtime.CompilerServices.Unsafe, MemoryMarshal,
//      CollectionsMarshal or GCHandle (unsafe-ref); a by-reference use (ref/out/in/ref readonly argument with or without
//      the keyword, ref local, ref return, address-of) of a D-M1-23 value (byref-value: a local, helper parameter or
//      foreach variable that feeds a HookHub argument, or an element of an array that does); a deconstruction assignment
//      into an array element (deconstruct-element); a lambda converted to an expression tree or a System.Linq.Expressions
//      factory that takes a member name (expression-tree); Harmony.ReversePatch/CreateReversePatcher (reverse-patch);
//      a Harmony disposed, used as a `using` resource, converted to an interface or object, or passed as a type argument
//      (harmony-dispose); Harmony.Unpatch/UnpatchSelf/UnpatchAll/UnpatchCategory (harmony-uninstall); a write to a member
//      of HarmonyLib.Patch/Patches/PatchInfo (harmony-patch-setter); any MonoMod type (monomod); a reflection lookup of
//      methods, members, events, properties or constructors on typeof(X) or x.GetType() of an install-capable type
//      (reflect-install-type: a guarded or restricted type, EventInfo, a GameProxy Hook_* type, TwinCells.Platform), or
//      by an install member name (reflect-install-name: Patch, UnpatchSelf, AddEventHandler, CreateHook, AddHook, add_*,
//      ...), and a string constant naming such a type (reflect-install-string: "HarmonyLib.", "MonoMod.", "0Harmony",
//      "TwinCells.Platform."); an EventInfo accessor method used other than by a read of its metadata
//      (event-accessor: invoked, turned into a delegate, stored, passed or returned). Review round 6 (the round-6
//      verifiers' evasion samples E1-E17 and deny plants): __makeref/__refvalue/__reftype/__arglist and TypedReference,
//      ArgIterator, RuntimeArgumentHandle (typed-reference; WriteOf also names the value a __makeref aliases);
//      [UnsafeAccessor] other than a reviewed unsafe-accessor row of build/partspass-rules.tsv, and [UnsafeAccessorType]
//      (unsafe-accessor); extern methods, DllImport/LibraryImport and the other interop attributes, NativeLibrary,
//      NativeMemory, ComWrappers and every Marshal member except the five reads (pinvoke); an OpCodes field outside the
//      reviewed SRC set, an emitted OpCode that is not such a field (or ?: of two), an unmanaged EmitCalli (il-emit); any
//      System.Linq.Expressions method outside the reviewed read-only factories (expression-tree); field lookups on
//      String/Object/arrays, install-capable types (except a reflect-field-read row), part types (except a non-array
//      field by its constant name) and closures, non-public lookups on String/Object/arrays, and SetValue on such objects
//      (reflect-field); enumerating this assembly or an install-capable one, and Module.Resolve* on their modules
//      (reflect-assembly). harmony-dispose fails closed: a Harmony value may only stand where it stays a Harmony
//      (HarmonyValueUse), no type is built from Harmony, no part type derives from it. reflect-install-type also fails
//      closed on the Type value: typeof(X) or x.GetType() of an install-capable X flows only to a HookHub argument, a
//      comparison, a reflection lookup (checked), a Name read or its Assembly's Location/FullName/GetName, through
//      one-initializer locals and part-method parameters (ValueUse); the lookup check follows locals, static readonly
//      fields, ?:/?? and part-method parameters to their call sites (ReflTargets). reflect-install-string also covers
//      the restricted-type names, the banned framework types, String's internal field names and the exact simple names of
//      the install types; M1 B6a: except the one constant argument of TwinCells.Startup.EnvironmentPins.FileMatches when it
//      is exactly a reviewed filematches-file row (D-M1-08: `FileMatches("0Harmony.dll")`, IsFileMatchesFile). Accepted residual (named here and in build/deny-list.tsv): reflection whose Type the pass cannot
//      resolve (an Assembly enumerated by a computed name, MemberInfo.DeclaringType of a computed member, a Type held in
//      a variable written more than once or in a mutable field) together with a computed member name; a multi-target
//      patch method invoked through such reflection (GetMethods() + a filter, a computed name: it throws
//      TargetParameterCountException, review round 6 M-getmethods-filter); IL emitted with the reviewed SRC opcode set.
//      G-PARITY reports any reflective or emitting call the port adds as an unexplained hunk, and each parts batch gets a
//      review of its diff (D-M1-30). An install route that no compile reference of B1 offers (a library added later)
//      needs its own rows in the batch that adds it.
//   2. Extracts every HookHub install (HookHub.Patch, HookHub.AddEvent) with the argument rule D-M1-23: an argument is
//      (a) a compile-time constant, typeof or nameof; (b) a parameter of a private static helper of the same part,
//      expanded once per call site, one level deep (the call-site argument may not be a parameter itself); (c) an element
//      of a static readonly array field of the part or of an inline array, iterated directly by foreach (one row per
//      element); review round 4: the array is one-dimensional with an immutable element type (string, System.Type, an
//      enum, a primitive) and its elements are (a) values, so no jagged array and no array of designator results, and a
//      string equal to such a field's name anywhere in parts/ fails (a reflective write by name). Also accepted: a local
//      with one initializer and no other write, `a ?? b`, and `c ? x : y` whose condition compares such values (so
//      `pre == null ? null : HookHub.Prefix(t, pre)` works). A designator whose name evaluates to null fails the build
//      (review round 4: one platform contract, below). Anything else fails the build, including a user-defined conversion,
//      default(struct), a write through a `ref` alias of a local or helper parameter, a non-private array field written
//      anywhere in the compilation and (review round 3) a mutable value that the extraction would read too early: an
//      array held by a local or a helper parameter that is used other than as a foreach collection, an element read,
//      .Length or a direct HookHub argument (an element write, Array.Fill, aliasing, ref/out); a HookHub designator
//      result held by a local or parameter that is used other than as a direct HookHub argument (a HarmonyMethod field
//      write such as `pre.priority = 900`); a helper parameter of any other non-immutable type used other than as a
//      HookHub argument or in a null test; `??` or a null comparison on a designator result; (review round 4) a designator
//      called with a null name; (review round 5) a by-reference use of a value the extraction reads (deny-list row
//      byref-value), decided on the operation tree: an `in` or `ref readonly` argument with or without the keyword, a
//      foreach variable passed by reference, an array element passed by reference or written by a deconstruction.
//      M1 B5a (the first ported parts): also accepted, a local, or a static field of the part, of a member type
//      (MethodBase, MethodInfo, ConstructorInfo, EventInfo) whose writes are all null but exactly one plain assignment of a
//      target or event designator result (SRC's `MethodInfo target=null; try { target=..; } catch { if(target!=null) ..
//      }`, part 14's `static EventInfo Hook`); a by-reference use, any other write, two designator writes, a value that is
//      neither null nor such a result, and a string in parts/ equal to the field's name fail. Such a result cannot change
//      in place, so only a patch designator result (a HarmonyMethod) is held to the direct-argument rule above.
//      M1 B5b (gap G-B5-1): `typeof(T).MakeByRefType()`, inline or through a local with one initializer, is the
//      by-reference argument type T& (SRC DownedAnchorPatch.cs:83-86); a by-reference parameter (out, ref, in) of the
//      target matches only a by-reference argument type and a by-value one only a by-value type, as HookHub.TypesMatch.
//      The one platform contract this relies on (B3 implements it, G10 asserts it): every HookHub
//      designator returns its member or throws (a null name throws); it never returns null. "No patch method" is written
//      `name == null ? null : HookHub.Prefix(t, name)`, which never calls the designator with null.
//      HookHub.Unpatch and HookHub.Remove (uninstall roles) are not extracted; their ModuleId must be the part's constant.
//      M1 B7a: a local function declared in a part method is a (b) helper too (SRC parts 23 and 24 install through a local
//      `Patch(target, prefix, ...)`), with the same rules (direct calls, no parameter written or passed by reference, one
//      level); its captured variables are locals of the containing method, evaluated as such. A lambda is no helper.
//   3. Writes the G-PATCH build data (patch-targets.txt and patch-methods.tsv lines; build.ps1 compares them with the
//      committed files, -UpdatePatchData rewrites them).
//   4. Inserts `global::TwinCells.Platform.PatchCounters.Hit(<slot>);` as the first statement of every counted method
//      (on the line of its open brace): Harmony prefix/postfix/finalizer methods, native-hook probes and the transpiler
//      helpers listed in build/transpilers.tsv. A prefix/postfix/finalizer method installed on more than one target gets
//      an optional int sub-slot and calls Hit(<slot>, sub). HookHub installs a generated entry that supplies the
//      target's constant sub-slot. Direct calls use the default (0).
//      Slot = position of the method in patch-methods.tsv order (part order, then method key).
//   5. Rewrites `HookHub.Matched(n)` inside each `reported` transpiler of build/transpilers.tsv to
//      `HookHub.Matched(<slot>, n)` with the transpiler's slot from that file. M1 B7a (gap G3-P-4): a reported transpiler
//      installed on more than one target has one row per target; it must declare `MethodBase __originalMethod` and its
//      report becomes `HookHub.Matched(<first slot>, n, __originalMethod)` (the call in the method's own body); HookHub
//      reports to the row of the same part and transpiler whose target is the method Harmony rebuilt.
//   6. Checks build/subfeatures.tsv: every extracted patch method (all four kinds) and native probe has exactly one row.
//   7. JIT parity (D-M1-04): adds [MethodImpl(NoInlining | NoOptimization)] to every declared method, accessor,
//      operator, destructor, explicit constructor, local function and lambda under parts/, merging into an existing
//      [MethodImpl]. A simple lambda `x => e` is written `(x) => e`; an expression-bodied property or indexer becomes
//      `{ [MethodImpl(...)] get => e; }`; an attributed lambda that is a collection-expression element or a bracketed
//      argument is wrapped in parentheses, so the text re-parses (review round 3). Never adds a constructor. Exempt
//      (reported, not attributed): iterator and async members, lambdas converted to expression trees, anonymous
//      `delegate { }` methods, query expressions (their clause lambdas), field-like events, primary constructors, record
//      members. Fails: [MethodImpl(AggressiveOptimization)]; a partial method, constructor, property accessor or event
//      accessor whose declaring part carries [MethodImpl]; an attributed lambda or local function inside an argument
//      that a [CallerArgumentExpression] parameter captures (the rewrite would change the captured text).
//   8. Multi-target guard (D-M1-03, B1a-6; review round 3): a multi-target patch method may be named only inside a
//      HookHub designator that an extracted install consumes (review round 4: not a standalone designator, whose result a
//      part can invoke; a designator passed directly to HookHub.Unpatch/Remove is accepted, HookHub never invokes it) or
//      an accepted D-M1-23 helper call-site argument whose parameter only feeds such designators: nameof elsewhere, a
//      method group, and any string constant equal to its name (or ending in ":Name" or ".Name") anywhere in any part
//      fail the build. Review round 4: a counted method has one counter key per <kind>/<target>: several uses only as
//      Harmony prefix/postfix/finalizer on distinct targets (sub-slots); a Harmony use next to a native probe or a
//      transpiler-helper use, or two kinds on one target, fail the build. selfAsserted transpilers are part 18's only.
// M1 B3a: (a) build/transpilers.tsv holds the rows of every part; a row of a part that is not built is checked for its form
// only (its folder, Type::Method, mode, and an expected count that is one positive integer, gap G2-B3-3); the batch that
// ports the part cross-checks it. (b) A transpiler helper that several rows of one part list gets one counter key whose
// target joins their targets with '|' (gap G-B3-7). (c) HookHub.ReversePatch(ModuleId, original, standin) is the reviewed
// reverse-patch route (gap G-B3-8): extracted as kind 'reverse' (the stand-in a static method of the part, not counted, no
// subfeatures.tsv row); Harmony.ReversePatch stays a deny-list row.
// Every edit is made without a new line break, so line numbers (CallerLineNumber, PDB sequence points) stay those of the
// file on disk; the pass checks this per tree. Trees are replaced in place (ReplaceSyntaxTree), so the source order and
// with it every legacy ordinal stay unchanged. With no parts/ tree the pass returns the input compilation untouched.
//
// The platform contract this pass binds to (implemented by B2/B3; the parts code names it, the pass recognises it by
// symbol, so `using static` and named arguments work):
//   TwinCells.Platform.HookHub
//     target designators (return MethodBase): Method(Type, string name, params Type[] args)  -- no args: the name must be
//       unique among the declared methods of the type (any access, static or instance); typeof(void) as the one argument
//       type: the parameterless overload (M1 B3c, gap G-B3-9; the target key then ends "()"); Ctor(Type, params Type[]);
//       Getter(Type, string); Setter(Type, string); Explicit(Type iface, string name, Type impl);
//       Dccm(string type, string member, string signature); Nested(Type, string prefix)
//     event designator (returns EventInfo): Event(Type, string name)
//     patch designators (return HarmonyMethod): Prefix/Postfix/Finalizer/Transpiler(Type, string name, <priority>,
//       <before>, <after>) -- the last three are read by parameter name (int, string[] or string, string[] or string)
//     installs: Patch(ModuleId, Harmony, MethodBase target, HarmonyMethod prefix, postfix, transpiler, finalizer)
//       (parameters found by type; the HarmonyMethod parameters by these four names);
//       ReversePatch(ModuleId, MethodBase original, MethodBase standin) (M1 B3a, kind 'reverse');
//       AddEvent(ModuleId, EventInfo, Delegate handler, MethodBase probe) -- the counted method is the probe (a
//       HookHub.Method designator of a method of the part) or, without one, the handler's method group. Review round 6
//       (finding "AddEvent probe is not tied to the handler"): a probe names the handler's own method (method group), a
//       method the lambda handler calls, or the probe of a reviewed addevent-probe row of build/partspass-rules.tsv for that
//       event (a DynamicMethod handler). M1 B8a (migration design 1.4 item 7): without a probe and with a handler that is no
//       method group of the part, accepted only inside the part method of a reviewed addevent-giveback row for that event
//       (the give-back of another module's taken-over handler); such a call is not extracted (no counter, no subfeatures row)
//     Matched(int sites) in source; the build rewrites it to Matched(int slot, int sites), or (M1 B7a, a reported
//       transpiler with a row per target) to Matched(int slot, int sites, MethodBase original)
//   TwinCells.Platform.PatchCounters.Hit(int slot) and Hit(int slot, int sub)
//   TwinCells.Platform.ModuleId: enum value NN and member name <ModuleId> of the folder parts/NN-<ModuleId>/
// Committed data files (columns separated by one TAB; '#' lines and blank lines ignored):
//   build/transpilers.tsv  slot, part (NN-ModuleId), transpiler (Type::Method), target (target key as in
//                          patch-targets.txt), expected count, reported|selfAsserted, helpers ('-' or comma-separated
//                          Type::Method), [note]
//   build/subfeatures.tsv  part, source (parts|worker), method (Type::Method), sub-feature, [note]
//   build/hookhub-api.tsv  member, role (install|install-native|uninstall|uninstall-native|report|target|event|patch),
//                          source; shared with build/gates/ILParity.cs (review round 3)
//   build/partspass-rules.tsv  rule (guarded-namespace|guarded-assembly|guarded-type|guarded-member|restricted-type|
//                          unsafe-accessor|reflect-field-read|addevent-probe), value, source (review rounds 3, 4 and 6)
//   build/deny-list.tsv    id, scope (parts|all), construct, reason (review round 5, D-M1-30; class DenyList)
// Generated data (header written by build.ps1):
//   patch-targets.txt      part, kind, target, method, owner, priority, before, after, site
//   patch-methods.tsv      slot, sub, part, kind, method, target   (sub '-' = single target; 0 = direct calls)
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace TwinCells.Build
{
    /// <summary>One compiled source file under parts/.</summary>
    public sealed class PartSource
    {
        public SyntaxTree Tree;
        /// <summary>parts/NN-ModuleId/file.cs</summary>
        public string RelPath;
        /// <summary>NN-ModuleId</summary>
        public string Folder;
        public int Number;
        public string ModuleId;
    }

    public sealed class PassInput
    {
        public CSharpCompilation Compilation;
        public List<PartSource> Parts = new List<PartSource>();
        /// <summary>Raw lines of build/transpilers.tsv (empty when the file does not exist).</summary>
        public List<string> TranspilerLines = new List<string>();
        /// <summary>Raw lines of build/subfeatures.tsv (empty when the file does not exist).</summary>
        public List<string> SubfeatureLines = new List<string>();
        /// <summary>Raw lines of build/hookhub-api.tsv (M1 B1 review round 3: the HookHub members parts may call; required
        /// when parts/ has sources).</summary>
        public List<string> HookHubApiLines = new List<string>();
        /// <summary>Raw lines of build/partspass-rules.tsv (M1 B1 review round 3: the reviewed HarmonyLib/MonoMod types and
        /// members parts may use; required when parts/ has sources).</summary>
        public List<string> RulesLines = new List<string>();
        /// <summary>Raw lines of build/deny-list.tsv (M1 B1 review round 5, D-M1-30: the reviewed deny list; required when
        /// parts/ has sources).</summary>
        public List<string> DenyListLines = new List<string>();
    }

    public sealed class PassReport
    {
        public int PartFiles, TreesChanged;
        public int JitpMethods, JitpMerged, JitpAlready, JitpNoBody, LambdasParenthesised, PropertiesExpanded;
        public SortedDictionary<string, int> JitpExempt = new SortedDictionary<string, int>(StringComparer.Ordinal);
        /// <summary>Types whose field or property initialisers run in a compiler-made .ctor/.cctor (accepted residual).</summary>
        public int ImplicitInitializers;
        public int Installs, Targets, TypedTargets, DeferredTargets, DccmTargets, NestedTargets, NativeHooks;
        public int CounterSlots, SubSlots, MultiTargetMethods, HelperExpansions, ForeachExpansions;
        public int Transpilers, Reported, SelfAsserted, MatchedRewrites, Helpers;
        public List<string> Exempt = new List<string>();
        public List<string> MultiTarget = new List<string>();
        public List<string> HelperSites = new List<string>();
        public List<string> Changed = new List<string>();
    }

    public sealed class PassResult
    {
        public CSharpCompilation Output;
        public List<string> Errors = new List<string>();
        public List<SyntaxTree> OldTrees = new List<SyntaxTree>();
        public List<SyntaxTree> NewTrees = new List<SyntaxTree>();
        public List<string> PatchTargets = new List<string>();
        public List<string> PatchMethods = new List<string>();
        public PassReport Report = new PassReport();
    }

    public static class PartsPass
    {
        public const string HookHubType = "TwinCells.Platform.HookHub";
        public const string CountersType = "TwinCells.Platform.PatchCounters";
        public const string ModuleIdType = "TwinCells.Platform.ModuleId";
        public static readonly string[] PatchTargetsHeader = { "part", "kind", "target", "method", "owner", "priority", "before", "after", "site" };
        public static readonly string[] PatchMethodsHeader = { "slot", "sub", "part", "kind", "method", "target" };

        /// <summary>Set once by build.ps1 after Add-Type (SHA-256 of this file), to detect a stale copy in a session.</summary>
        public static string LoadedSourceSha256;

        public static PassResult Run(PassInput input) => new Pass(input).Execute();
    }

    // ------------------------------------------------------------------------------------------------------------------
    // parts/order.tsv (migration design 1.8 item 2)
    // ------------------------------------------------------------------------------------------------------------------
    public sealed class OrderEntry
    {
        public int Line, Seq;
        public string Folder, File, RelPath, SrcSha256, Change, Note;
    }

    public sealed class OrderResult
    {
        public List<OrderEntry> Entries = new List<OrderEntry>();
        public List<OrderEntry> Compiled = new List<OrderEntry>();
        public List<string> Errors = new List<string>();
    }

    public static class PartsOrder
    {
        /// <summary>The 30 Alpha2 folders in parts.json order (migration design table 1.2), then Twin Cells parts.</summary>
        public static readonly string[] Folders =
        {
            "01-CorpseRotation", "02-DeadCamera", "03-Diag", "04-DialogPresence", "05-DownedAnchor", "06-Flint", "07-Frame",
            "08-Inventory", "09-Load", "10-Lobby", "11-MobRegistration", "12-Network", "13-Perf", "14-Revive", "15-RuneDrop",
            "16-ShrineDeath", "17-Shrine", "18-SteamInvite", "19-SyncFixes", "20-Opt", "21-BossOutro", "22-BossTarget",
            "23-BranchVisibility", "24-Combo", "25-DeathSound", "26-Nameplate", "27-Pad", "28-PartyHud", "29-ReviveCost",
            "30-TransitionGate", "31-CoopGuide",
        };

        /// <summary>Folders whose files must be in OrdinalIgnoreCase order: CSF's static initialisers need it (G5 R1); it
        /// equals the parts.json files[] order of CoopSyncFixes (38 files).</summary>
        public static readonly string[] OrdinalIgnoreCaseFolders = { "19-SyncFixes" };

        /// <summary>unchanged = the SRC file (SHA-256 checked, raw or with either line ending); edited = changed from SRC;
        /// deleted = an SRC file M1 does not compile (must not exist); new = no SRC file (SHA-256 column '-').</summary>
        public static readonly string[] Changes = { "unchanged", "edited", "deleted", "new" };

        /// <param name="orderLines">raw lines of parts/order.tsv</param>
        /// <param name="diskFiles">every *.cs file under parts/ (any depth) as "parts/..." with '/' separators</param>
        /// <param name="hashes">accepted SHA-256 values (upper-case hex) per disk file: raw, CRLF->LF, LF->CRLF</param>
        public static OrderResult Validate(IList<string> orderLines, IList<string> diskFiles, IDictionary<string, string[]> hashes)
        {
            var r = new OrderResult();
            var disk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in diskFiles) disk[f] = f;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int expectSeq = 1, lastFolder = -1;
            for (int i = 0; i < orderLines.Count; i++)
            {
                var raw = orderLines[i];
                if (raw == null || raw.Trim().Length == 0 || raw.StartsWith("#", StringComparison.Ordinal)) continue;
                string at = "parts/order.tsv:" + (i + 1) + ": ";
                var c = raw.TrimEnd('\r').Split('\t');
                if (c.Length < 5 || c.Length > 6) { r.Errors.Add(at + "5 columns (seq, folder, file, SRC SHA-256, change) and an optional note expected"); continue; }
                var e = new OrderEntry { Line = i + 1, Folder = c[1], File = c[2], SrcSha256 = c[3], Change = c[4], Note = c.Length > 5 ? c[5] : "" };
                if (!int.TryParse(c[0], NumberStyles.None, CultureInfo.InvariantCulture, out e.Seq) || e.Seq != expectSeq)
                    r.Errors.Add(at + "seq '" + c[0] + "', expected " + expectSeq);
                expectSeq++;
                int fi = Array.IndexOf(Folders, e.Folder);
                if (fi < 0) { r.Errors.Add(at + "unknown part folder '" + e.Folder + "'"); continue; }
                if (fi < lastFolder) r.Errors.Add(at + "folder " + e.Folder + " after " + Folders[lastFolder] + ": parts must follow parts.json order, one block per part");
                lastFolder = Math.Max(lastFolder, fi);
                if (e.File.Length == 0 || e.File.StartsWith("/", StringComparison.Ordinal) || e.File.Contains("\\") || e.File.Split('/').Any(s => s.Length == 0 || s == "." || s == "..") ||
                    !e.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                { r.Errors.Add(at + "bad file '" + e.File + "' (a relative *.cs path with '/')"); continue; }
                e.RelPath = "parts/" + e.Folder + "/" + e.File;
                if (Array.IndexOf(Changes, e.Change) < 0) r.Errors.Add(at + "change class '" + e.Change + "' is not one of " + string.Join("|", Changes));
                bool hexOk = e.SrcSha256.Length == 64 && e.SrcSha256.All(ch => (ch >= '0' && ch <= '9') || (ch >= 'A' && ch <= 'F'));
                if (e.Change == "new" ? e.SrcSha256 != "-" : !hexOk) r.Errors.Add(at + "SRC SHA-256 must be 64 upper-case hex digits, or '-' for class new");
                if (!seen.Add(e.RelPath)) { r.Errors.Add(at + "duplicate entry " + e.RelPath); continue; }
                r.Entries.Add(e);
                bool exists = disk.TryGetValue(e.RelPath, out var actual);
                if (e.Change == "deleted")
                {
                    if (exists) r.Errors.Add(at + e.RelPath + " is class deleted but exists");
                    continue;
                }
                if (!exists) { r.Errors.Add(at + "listed file is missing: " + e.RelPath); continue; }
                if (!string.Equals(actual, e.RelPath, StringComparison.Ordinal)) r.Errors.Add(at + "case differs: listed " + e.RelPath + ", on disk " + actual);
                if (e.Change == "unchanged" && hexOk && (!hashes.TryGetValue(actual, out var hs) || !hs.Contains(e.SrcSha256, StringComparer.Ordinal)))
                    r.Errors.Add(at + e.RelPath + " is class unchanged but its SHA-256 differs from the SRC pin");
                r.Compiled.Add(e);
            }
            var listed = new HashSet<string>(r.Compiled.Select(x => x.RelPath), StringComparer.OrdinalIgnoreCase);
            foreach (var f in diskFiles.OrderBy(x => x, StringComparer.Ordinal))
                if (!listed.Contains(f)) r.Errors.Add("parts/order.tsv: " + f + " is not listed (every .cs file under parts/ must be)");
            foreach (var folder in OrdinalIgnoreCaseFolders)
            {
                var names = r.Entries.Where(x => x.Folder == folder).Select(x => x.File).ToArray();
                var sorted = names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                if (!names.SequenceEqual(sorted, StringComparer.Ordinal))
                    r.Errors.Add("parts/order.tsv: " + folder + " files are not in OrdinalIgnoreCase order (parts.json files[] order; CSF static initialisers depend on it)");
            }
            return r;
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Build facts: type-origin.tsv, empty catches
    // ------------------------------------------------------------------------------------------------------------------
    public static class BuildFacts
    {
        /// <summary>Origin of a source file by its mapped path (mapPrefix + rel): legacy, parts/NN-X, src, worker, generated.</summary>
        public static string OriginOfPath(string path, string mapPrefix)
        {
            var p = path ?? "";
            if (mapPrefix != null && p.StartsWith(mapPrefix, StringComparison.Ordinal)) p = p.Substring(mapPrefix.Length);
            var seg = p.Split('/');
            switch (seg[0])
            {
                case "legacy": return "legacy";
                case "parts": return seg.Length > 2 ? "parts/" + seg[1] : "parts";
                case "src": return "src";
                case "src.SteamWorker": return "worker";
                default: return "generated";
            }
        }

        /// <summary>One line "type<TAB>origin" per type declared in source (ILTool type names: Namespace.Type/Nested,
        /// metadata arity), sorted ordinally. A type declared in files of several origins lists them joined by '+'.</summary>
        public static List<string> TypeOrigins(Compilation compilation, string mapPrefix)
        {
            var lines = new List<string>();
            var stack = new Stack<INamespaceOrTypeSymbol>();
            stack.Push(compilation.Assembly.GlobalNamespace);
            while (stack.Count > 0)
            {
                var ns = stack.Pop();
                if (ns is INamespaceSymbol n) foreach (var c in n.GetNamespaceMembers()) stack.Push(c);
                foreach (var t in ns.GetTypeMembers())
                {
                    var origins = t.DeclaringSyntaxReferences.Select(r => OriginOfPath(r.SyntaxTree.FilePath, mapPrefix)).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
                    lines.Add(Pass.TypeKey(t) + "\t" + (origins.Count == 0 ? "implicit" : string.Join("+", origins)));
                    stack.Push(t);
                }
            }
            lines.Sort(StringComparer.Ordinal);
            return lines;
        }

        /// <summary>catch clauses whose block holds no statement (comments do not count as statements).</summary>
        public static int EmptyCatches(SyntaxTree tree) =>
            tree.GetRoot().DescendantNodes().OfType<CatchClauseSyntax>().Count(c => c.Block != null && c.Block.Statements.Count == 0);

        /// <summary>Line count of a tree's text (used to prove that the pass adds no line break).</summary>
        public static int LineCount(SyntaxTree tree) => tree.GetText().Lines.Count;
    }

    // ------------------------------------------------------------------------------------------------------------------
    // The deny list (M1 decision D-M1-30; B1 review round 5): build/deny-list.tsv
    // ------------------------------------------------------------------------------------------------------------------
    /// <summary>G-PARITY and the parts pass catch honest porting mistakes; deliberate-evasion constructs are not analysed
    /// deeply but banned wholesale (D-M1-30). Each row of build/deny-list.tsv (id, scope, construct, reason) names one
    /// check whose code is fixed here: scope "parts" rows are enforced by the parts pass on parts/ (Pass.DenyScan, and the
    /// D-M1-23 evaluator for byref-value), scope "all" rows by build/build.ps1 and the R-opt child of
    /// build/gates/Build-ParityRef.ps1 on every compiled source (TypeConflicts). A row whose id names no check, or a check
    /// without its reviewed row, is a list error (the build fails): the list and the code stay one.</summary>
    public static class DenyList
    {
        /// <summary>The checks of scope "parts" (Pass.DenyScan; byref-value in the D-M1-23 evaluator).</summary>
        public static readonly string[] PartsIds =
        {
            "unsafe-ref", "byref-value", "deconstruct-element", "expression-tree", "reverse-patch", "harmony-dispose", "harmony-uninstall",
            "harmony-patch-setter", "monomod", "reflect-install-type", "reflect-install-name", "reflect-install-string", "event-accessor",
            // review round 6 (D-M1-30 findings E1-E17 and the gate lens's deny plants)
            "typed-reference", "unsafe-accessor", "pinvoke", "il-emit", "reflect-field", "reflect-assembly",
        };
        /// <summary>The checks of scope "all" (every compiled source: legacy/, parts/, src/, build/generated/, the worker).</summary>
        public static readonly string[] AllIds = { "type-conflict-diagnostic", "type-conflict-pragma" };
        /// <summary>The type-conflict diagnostics: a source type or namespace that conflicts with an imported one binds the
        /// source one silently (warnings by default; build/lib/CompileOptions.ps1 raises them to errors).</summary>
        public static readonly string[] TypeConflictIds = { "CS0435", "CS0436", "CS0437", "CS0438" };

        /// <summary>The rows of build/deny-list.tsv: 4 columns, a known id of its scope, a construct and a reason, no id twice,
        /// and every known id has its row. Returns the errors (none = valid).</summary>
        public static List<string> Validate(IList<string> lines)
        {
            var errors = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; lines != null && i < lines.Count; i++)
            {
                var l = (lines[i] ?? "").TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                string at = "build/deny-list.tsv:" + (i + 1) + ": ";
                var c = l.Split('\t');
                if (c.Length != 4) { errors.Add(at + "4 columns (id, scope, construct, reason) expected"); continue; }
                var known = c[1] == "parts" ? PartsIds : c[1] == "all" ? AllIds : null;
                if (known == null) { errors.Add(at + "scope must be parts or all"); continue; }
                if (Array.IndexOf(known, c[0]) < 0) { errors.Add(at + "no check of scope " + c[1] + " has the id '" + c[0] + "' (" + string.Join(", ", known) + ")"); continue; }
                if (c[2].Trim().Length == 0 || c[2] == "-" || c[3].Trim().Length == 0 || c[3] == "-") { errors.Add(at + "a reviewed row names its construct and its reason"); continue; }
                if (!seen.Add(c[0])) { errors.Add(at + "duplicate id " + c[0]); continue; }
            }
            foreach (var id in PartsIds.Concat(AllIds))
                if (!seen.Contains(id)) errors.Add("build/deny-list.tsv: the check '" + id + "' has no reviewed row (the list is required: M1 decision D-M1-30)");
            return errors;
        }

        /// <summary>The scope-"all" rows on a set of syntax trees and the compile diagnostics: every CS0435-CS0438 diagnostic,
        /// reported or suppressed (New-TcCompilationOptions reports suppressed diagnostics), is a hit of
        /// type-conflict-diagnostic; every `#pragma warning disable` that names no code or names CS0435-CS0438 in any spelling
        /// (CS0436, cs436, 436, 0436) is a hit of type-conflict-pragma. One line per hit, sorted.</summary>
        public static List<string> TypeConflicts(IEnumerable<SyntaxTree> trees, IEnumerable<Diagnostic> diagnostics)
        {
            var hits = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var t in trees ?? Enumerable.Empty<SyntaxTree>())
            {
                foreach (var d in t.GetRoot().DescendantNodes(descendIntoTrivia: true).OfType<PragmaWarningDirectiveTriviaSyntax>())
                {
                    if (!d.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword)) continue;
                    var codes = d.ErrorCodes.Select(PragmaCode).ToList();
                    if (codes.Count > 0 && !codes.Any(x => Array.IndexOf(TypeConflictIds, x) >= 0)) continue;
                    var line = d.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    hits.Add(t.FilePath + ":" + line.ToString(CultureInfo.InvariantCulture) + ": deny-list type-conflict-pragma: '" + d.ToString().Trim() +
                             "' (a bare disable, or one naming CS0435-CS0438, would hide a type conflict; build/deny-list.tsv)");
                }
            }
            foreach (var d in diagnostics ?? Enumerable.Empty<Diagnostic>())
            {
                if (Array.IndexOf(TypeConflictIds, d.Id) < 0) continue;
                var span = d.Location.GetLineSpan();
                hits.Add((span.Path ?? "?") + ":" + (span.StartLinePosition.Line + 1).ToString(CultureInfo.InvariantCulture) + ": deny-list type-conflict-diagnostic: " + d.Id +
                         (d.IsSuppressed ? " (suppressed)" : "") + " " + d.GetMessage(CultureInfo.InvariantCulture) + " (build/deny-list.tsv)");
            }
            return hits.ToList();
        }

        /// <summary>A pragma error code as "CSnnnn": an identifier (CS0436, cs436) or a number (436, 0436); other text as is.</summary>
        static string PragmaCode(ExpressionSyntax e)
        {
            string digits = null;
            if (e is IdentifierNameSyntax id)
            {
                var s = id.Identifier.ValueText;
                if (s.Length > 2 && s.StartsWith("CS", StringComparison.OrdinalIgnoreCase) && s.Substring(2).All(char.IsDigit)) digits = s.Substring(2);
                else return s;
            }
            else if (e is LiteralExpressionSyntax lit && lit.Token.Value is int n) digits = n.ToString(CultureInfo.InvariantCulture);
            else return e.ToString();
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? "CS" + v.ToString("D4", CultureInfo.InvariantCulture) : "CS" + digits;
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // The pass
    // ------------------------------------------------------------------------------------------------------------------
    internal sealed class Pass
    {
        /// <summary>The HookHub members the pass knows, by role (review round 3: build/hookhub-api.tsv lists which of them
        /// parts may call; a HookHub member it does not list is a build error). Same table as ILParity.cs ParityRules.</summary>
        static readonly Dictionary<string, string[]> HubRoles = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["install"] = new[] { "Patch" }, ["install-native"] = new[] { "AddEvent" }, ["uninstall"] = new[] { "Unpatch" },
            ["uninstall-native"] = new[] { "Remove" }, ["report"] = new[] { "Matched" },
            ["target"] = new[] { "Method", "Ctor", "Getter", "Setter", "Explicit", "Dccm", "Nested" }, ["event"] = new[] { "Event" },
            ["patch"] = new[] { "Prefix", "Postfix", "Finalizer", "Transpiler" },
            // M1 B3a (gap G-B3-8): HookHub.ReversePatch(ModuleId, original, standin), extracted as kind 'reverse'
            ["reverse"] = new[] { "ReversePatch" },
        };
        static readonly string[] KnownRules = { "guarded-namespace", "guarded-assembly", "guarded-type", "guarded-member", "restricted-type", "unsafe-accessor", "addevent-probe", "reflect-field-read", "install-type-table", "filematches-file", "addevent-giveback" };
        /// <summary>Review round 6: the UnsafeAccessorKind names a reviewed unsafe-accessor row may carry.</summary>
        static readonly string[] AccessorKinds = { "Field", "StaticField", "Method", "StaticMethod", "Constructor" };
        static readonly string[] PatchKinds = { "prefix", "postfix", "transpiler", "finalizer" };
        const string MethodImplType = "System.Runtime.CompilerServices.MethodImplAttribute";
        const string CallerArgumentExpressionType = "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute";
        const string Opts = "global::System.Runtime.CompilerServices.MethodImplOptions";
        const int JitpFlags = 0x08 | 0x40; // NoInlining | NoOptimization

        readonly PassInput input;
        readonly CSharpCompilation comp;
        readonly PassResult result = new PassResult();
        readonly PassReport report;
        readonly List<string> errors;
        readonly Dictionary<SyntaxTree, PartSource> partOf = new Dictionary<SyntaxTree, PartSource>();
        readonly Dictionary<SyntaxTree, SemanticModel> models = new Dictionary<SyntaxTree, SemanticModel>();
        readonly HashSet<string> builtFolders = new HashSet<string>(StringComparer.Ordinal);

        // collected in parts/ trees
        readonly List<(IInvocationOperation Op, PartSource Part)> installs = new List<(IInvocationOperation, PartSource)>();
        readonly List<(IInvocationOperation Op, PartSource Part)> designators = new List<(IInvocationOperation, PartSource)>();
        readonly List<(IInvocationOperation Op, PartSource Part)> matched = new List<(IInvocationOperation, PartSource)>();
        readonly Dictionary<IMethodSymbol, List<IInvocationOperation>> calls = new Dictionary<IMethodSymbol, List<IInvocationOperation>>(SymbolEqualityComparer.Default);
        readonly HashSet<SyntaxNode> visitedDesignators = new HashSet<SyntaxNode>();
        /// <summary>Per helper: the kind of its rejection (null = a valid D-M1-23 helper); the message is formatted per
        /// parameter (review round 2: a cached message named the first parameter).</summary>
        readonly Dictionary<IMethodSymbol, string> helperVerdict = new Dictionary<IMethodSymbol, string>(SymbolEqualityComparer.Default);
        /// <summary>D-M1-23 (b) helper call-site argument expressions that an expansion consumed -> the helper parameter.</summary>
        readonly Dictionary<SyntaxNode, IParameterSymbol> helperArgs = new Dictionary<SyntaxNode, IParameterSymbol>();
        readonly Dictionary<IParameterSymbol, bool> feedsHookHub = new Dictionary<IParameterSymbol, bool>(SymbolEqualityComparer.Default);
        readonly List<Row> rows = new List<Row>();
        PartSource cur;
        // review round 3: the reviewed lists (build/hookhub-api.tsv, build/partspass-rules.tsv)
        readonly Dictionary<string, string> hubRole = new Dictionary<string, string>(StringComparer.Ordinal);   // HookHub member name -> role
        readonly Dictionary<string, HashSet<string>> ruleSets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        readonly HashSet<string> memberRestricted = new HashSet<string>(StringComparer.Ordinal);   // types with guarded-member rows
        readonly List<(IInvocationOperation Op, PartSource Part)> uninstalls = new List<(IInvocationOperation, PartSource)>();
        // helperExpansions / foreachExpansions count distinct expansions of the installs (review round 3: no double count)
        readonly SortedSet<string> helperSitesSeen = new SortedSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> foreachSeen = new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> errorSeen = new HashSet<string>(StringComparer.Ordinal);

        // planned edits, keyed by original syntax nodes
        internal readonly Dictionary<SyntaxNode, JAction> jitp = new Dictionary<SyntaxNode, JAction>();
        internal readonly Dictionary<SyntaxNode, CounterAction> counters = new Dictionary<SyntaxNode, CounterAction>();
        internal readonly Dictionary<SyntaxNode, int> matchedSlots = new Dictionary<SyntaxNode, int>();
        /// <summary>M1 B7a (gap G3-P-4): the Matched calls that also pass __originalMethod (a transpiler with a row per target).</summary>
        internal readonly HashSet<SyntaxNode> matchedOriginal = new HashSet<SyntaxNode>();

        public Pass(PassInput input)
        {
            this.input = input;
            comp = input.Compilation;
            report = result.Report;
            errors = result.Errors;
        }

        // ---------------------------------------------------------------- driver
        public PassResult Execute()
        {
            result.Output = comp;
            foreach (var p in input.Parts) { partOf[p.Tree] = p; builtFolders.Add(p.Folder); }
            report.PartFiles = input.Parts.Count;
            var tsv = ParseTranspilers();
            var subs = ParseSubfeatures();
            ParseLists();
            if (input.Parts.Count == 0 || errors.Count > 0) return result;
            if (hubRole.Count == 0) errors.Add("build/hookhub-api.tsv is empty or missing: parts/ has sources, and every HookHub call needs a reviewed row");
            if (ruleSets["guarded-namespace"].Count == 0 || ruleSets["guarded-type"].Count == 0) errors.Add("build/partspass-rules.tsv is empty or missing: parts/ has sources, and the guarded HarmonyLib/MonoMod lists are required");
            // review round 5 (D-M1-30): the reviewed deny list is required, every check with its row
            errors.AddRange(DenyList.Validate(input.DenyListLines));
            if (errors.Count > 0) return result;

            // review round 6 (minor finding): a type-conflict error in a part file names its deny row, as build.ps1 does for
            // the other sources
            foreach (var p in input.Parts)
                foreach (var d in Model(p.Tree).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
                    errors.Add(p.RelPath + ":" + (d.Location.GetLineSpan().StartLinePosition.Line + 1) + ": " + (Array.IndexOf(DenyList.TypeConflictIds, d.Id) >= 0 ? "deny-list type-conflict-diagnostic: " : "") +
                               "compile error " + d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture));
            if (errors.Count > 0) return result;

            Collect();
            EvaluateInstalls();
            EvaluateStandaloneDesignators();
            CheckInstallTypeofs();
            var transpilerSlots = CrossCheckTranspilers(tsv);
            PlanMatched(transpilerSlots);
            var slots = PlanCounters(tsv);
            CheckSubfeatures(subs);
            foreach (var p in input.Parts) { cur = p; PlanJitp(p); }
            CheckCallerArgumentExpressions();
            if (errors.Count > 0) return result;
            WriteData(slots);
            Rewrite();
            return result;
        }

        SemanticModel Model(SyntaxTree t)
        {
            if (!models.TryGetValue(t, out var m)) { m = comp.GetSemanticModel(t); models[t] = m; }
            return m;
        }

        // ---------------------------------------------------------------- data files
        sealed class TRow { public int Line, Slot; public string Part, Transpiler, Target, Expected, Mode; public List<string> Helpers = new List<string>(); public bool Used; }
        sealed class SRow { public int Line; public string Part, Source, Method, Sub; public bool Used; }

        /// <summary>M1 B3a (gap G2-B3-3): the rule of TranspilerExpect.TryParseCount (src/Platform/TranspilerExpect.cs): one
        /// positive decimal integer, no sign, no space.</summary>
        internal static bool PositiveCount(string text) =>
            !string.IsNullOrEmpty(text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1;

        List<TRow> ParseTranspilers()
        {
            var list = new List<TRow>(); var slots = new HashSet<int>();
            for (int i = 0; i < input.TranspilerLines.Count; i++)
            {
                var l = input.TranspilerLines[i];
                if (l == null || l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                string at = "build/transpilers.tsv:" + (i + 1) + ": ";
                var c = l.TrimEnd('\r').Split('\t');
                if (c.Length < 7 || c.Length > 8) { errors.Add(at + "7 columns (slot, part, transpiler, target, expected, reported|selfAsserted, helpers) and an optional note expected"); continue; }
                var r = new TRow { Line = i + 1, Part = c[1], Transpiler = c[2], Target = c[3], Expected = c[4], Mode = c[5] };
                if (!int.TryParse(c[0], NumberStyles.None, CultureInfo.InvariantCulture, out r.Slot) || r.Slot <= 0) errors.Add(at + "slot must be a positive integer");
                else if (!slots.Add(r.Slot)) errors.Add(at + "duplicate slot " + r.Slot);
                // M1 B3a: the file holds the rows of migration design 2.1 for every part, ported or not (a row of a part that is
                // not built yet is checked for its form only; the batch that ports the part cross-checks it below)
                if (Array.IndexOf(PartsOrder.Folders, r.Part) < 0) errors.Add(at + "part " + r.Part + " is not a parts/ folder NN-ModuleId (PartsOrder.Folders)");
                if (!r.Transpiler.Contains("::") || r.Target.Length == 0 || r.Expected.Length == 0) errors.Add(at + "transpiler (Type::Method), target and expected count are required");
                // M1 B3a (gap G2-B3-3): the expected count is one positive decimal integer, as the run-time TranspilerRow.TryParse
                // requires (M1 counts are exact; "0", "0-2" or "found 2" would pass here and fail at run time)
                else if (!PositiveCount(r.Expected)) errors.Add(at + "expected count '" + r.Expected + "' is not a positive integer (M1 counts are exact, D-M1-22)");
                if (r.Mode != "reported" && r.Mode != "selfAsserted") errors.Add(at + "mode must be reported or selfAsserted");
                // review round 4 (finding "selfAsserted is accepted for any part"): D-M1-24 makes only part 18's worker-made
                // transpilers self-asserted; every other transpiler reports its count with HookHub.Matched (D-M1-22)
                if (r.Mode == "selfAsserted" && r.Part != "18-SteamInvite") errors.Add(at + "selfAsserted is part 18's mode only (D-M1-24); " + r.Part + " reports its count with HookHub.Matched (D-M1-22)");
                if (c[6] != "-") foreach (var h in c[6].Split(',')) { if (!h.Contains("::")) errors.Add(at + "helper '" + h + "' is not Type::Method"); r.Helpers.Add(h); }
                list.Add(r);
            }
            return list;
        }

        /// <summary>build/hookhub-api.tsv (member, role, source) and build/partspass-rules.tsv (rule, value, source): each
        /// row is reviewed and names its source; a HookHub row must name a member the pass knows for its role.</summary>
        void ParseLists()
        {
            foreach (var k in KnownRules) ruleSets[k] = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < input.HookHubApiLines.Count; i++)
            {
                var l = (input.HookHubApiLines[i] ?? "").TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                string at = "build/hookhub-api.tsv:" + (i + 1) + ": ";
                var c = l.Split('\t');
                if (c.Length != 3) { errors.Add(at + "3 columns (member, role, source) expected"); continue; }
                if (!HubRoles.TryGetValue(c[1], out var names)) { errors.Add(at + "unknown role '" + c[1] + "'"); continue; }
                if (Array.IndexOf(names, c[0]) < 0) { errors.Add(at + "HookHub." + c[0] + " is not a " + c[1] + " member the parts pass can extract (" + string.Join(", ", names) + ")"); continue; }
                if (c[2].Trim().Length == 0 || c[2] == "-") { errors.Add(at + "a reviewed row names its source"); continue; }
                if (hubRole.ContainsKey(c[0])) { errors.Add(at + "duplicate member " + c[0]); continue; }
                hubRole[c[0]] = c[1];
            }
            for (int i = 0; i < input.RulesLines.Count; i++)
            {
                var l = (input.RulesLines[i] ?? "").TrimEnd('\r');
                if (l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                string at = "build/partspass-rules.tsv:" + (i + 1) + ": ";
                var c = l.Split('\t');
                if (c.Length != 3) { errors.Add(at + "3 columns (rule, value, source) expected"); continue; }
                if (!ruleSets.TryGetValue(c[0], out var set)) { errors.Add(at + "unknown rule '" + c[0] + "'"); continue; }
                if (c[1].Length == 0 || c[2].Trim().Length == 0 || c[2] == "-") { errors.Add(at + "a reviewed row names its value and its source"); continue; }
                // review round 6: unsafe-accessor rows are "target type|UnsafeAccessorKind|member name"; addevent-probe rows are
                // "event:Type::name>Type::Method" (the probe a non-method-group handler of that event counts in)
                if (c[0] == "unsafe-accessor") { var u = c[1].Split('|'); if (u.Length != 3 || u[0].Length == 0 || u[2].Length == 0 || Array.IndexOf(AccessorKinds, u[1]) < 0) { errors.Add(at + "an unsafe-accessor row is 'type|kind|name' with kind " + string.Join("/", AccessorKinds)); continue; } }
                if (c[0] == "addevent-probe") { var u = c[1].Split('>'); if (u.Length != 2 || !u[0].StartsWith("event:", StringComparison.Ordinal) || u[0].IndexOf("::", StringComparison.Ordinal) < 0 || u[1].IndexOf("::", StringComparison.Ordinal) < 0) { errors.Add(at + "an addevent-probe row is 'event:Type::name>Type::Method'"); continue; } }
                // M1 B8a: an addevent-giveback row is "event:Type::name>Type::Method", the part method that gives a taken-over handler back
                if (c[0] == "addevent-giveback") { var u = c[1].Split('>'); if (u.Length != 2 || !u[0].StartsWith("event:", StringComparison.Ordinal) || u[0].IndexOf("::", StringComparison.Ordinal) < 0 || u[1].IndexOf("::", StringComparison.Ordinal) < 0) { errors.Add(at + "an addevent-giveback row is 'event:Type::name>Type::Method'"); continue; } }
                // M1 B6a: a filematches-file row is a file name (EnvironmentPins.PinnedFiles), "<name>.dll" without a path
                if (c[0] == "filematches-file" && (!c[1].EndsWith(".dll", StringComparison.Ordinal) || c[1].IndexOfAny(new[] { '/', '\\', ':' }) >= 0)) { errors.Add(at + "a filematches-file row is a file name '<name>.dll'"); continue; }
                if (!set.Add(c[1])) { errors.Add(at + "duplicate " + c[0] + " row " + c[1]); continue; }
                if (c[0] == "guarded-member") memberRestricted.Add(c[1].Substring(0, Math.Max(0, c[1].LastIndexOf("::", StringComparison.Ordinal))));
            }
            foreach (var m in ruleSets["guarded-member"])
                if (!ruleSets["guarded-type"].Contains(m.Substring(0, Math.Max(0, m.LastIndexOf("::", StringComparison.Ordinal)))))
                    errors.Add("build/partspass-rules.tsv: guarded-member " + m + " belongs to no guarded-type row");
        }

        string HubRoleOf(IMethodSymbol m) => IsHookHub(m) && hubRole.TryGetValue(m.Name, out var r) ? r : null;
        bool IsDesignator(IMethodSymbol m) { var r = HubRoleOf(m); return r == "target" || r == "event" || r == "patch"; }

        List<SRow> ParseSubfeatures()
        {
            var list = new List<SRow>(); var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < input.SubfeatureLines.Count; i++)
            {
                var l = input.SubfeatureLines[i];
                if (l == null || l.Trim().Length == 0 || l.StartsWith("#", StringComparison.Ordinal)) continue;
                string at = "build/subfeatures.tsv:" + (i + 1) + ": ";
                var c = l.TrimEnd('\r').Split('\t');
                if (c.Length < 4 || c.Length > 5) { errors.Add(at + "4 columns (part, source, method, sub-feature) and an optional note expected"); continue; }
                var r = new SRow { Line = i + 1, Part = c[0], Source = c[1], Method = c[2], Sub = c[3] };
                if (!builtFolders.Contains(r.Part)) errors.Add(at + "part " + r.Part + " is not built (not in parts/order.tsv)");
                if (r.Source != "parts" && r.Source != "worker") errors.Add(at + "source must be parts or worker");
                if (!r.Method.Contains("::") || r.Sub.Length == 0) errors.Add(at + "method (Type::Method) and sub-feature are required");
                if (!keys.Add(r.Part + "\t" + r.Method)) errors.Add(at + "duplicate row for " + r.Part + " " + r.Method);
                list.Add(r);
            }
            return list;
        }

        // ---------------------------------------------------------------- collection and rejections
        void Collect()
        {
            // review round 6: the deny scan runs after every part's calls are collected (ReflTargets follows a helper
            // parameter to its call sites)
            foreach (var ps in input.Parts)
            {
                cur = ps;
                var model = Model(ps.Tree);
                RejectIndirectReferences(ps, model);
                CheckGuardedSymbols(ps, model);
                foreach (var node in ps.Tree.GetRoot().DescendantNodes())
                {
                    if (node is InvocationExpressionSyntax ie)
                    {
                        var iop = model.GetOperation(ie);
                        if (iop is IInvocationOperation op) Classify(op, ps);
                        else if (iop is IDynamicInvocationOperation) Error(ie, "dynamic call in parts/ ('" + Short(ie) + "'); dynamic dispatch could reach Harmony or a hook outside HookHub");
                    }
                    else if (node is IdentifierNameSyntax dn && dn.Identifier.ValueText == "dynamic" && (model.GetSymbolInfo(dn).Symbol ?? model.GetTypeInfo(dn).Type) is IDynamicTypeSymbol)
                        Error(dn, "the type dynamic in parts/; dynamic dispatch could reach Harmony or a hook outside HookHub");
                    // review round 2: real dynamic dispatch only (a member access that is the callee of a dynamic call is
                    // reported once, as that call)
                    else if ((node is MemberAccessExpressionSyntax || node is MemberBindingExpressionSyntax) && !(node.Parent is InvocationExpressionSyntax pi && pi.Expression == node))
                    {
                        if (model.GetOperation(node) is IDynamicMemberReferenceOperation)
                            Error(node, "dynamic member access in parts/ ('" + Short(node) + "'); dynamic dispatch could reach Harmony or a hook outside HookHub");
                    }
                    else if (node is ElementAccessExpressionSyntax || node is ElementBindingExpressionSyntax)
                    {
                        if (model.GetOperation(node) is IDynamicIndexerAccessOperation)
                            Error(node, "dynamic indexer access in parts/ ('" + Short(node) + "'); dynamic dispatch could reach Harmony or a hook outside HookHub");
                    }
                    else if (node is BaseObjectCreationExpressionSyntax)
                    {
                        if (model.GetOperation(node) is IDynamicObjectCreationOperation)
                            Error(node, "dynamic object creation in parts/ ('" + Short(node) + "'); dynamic dispatch could reach Harmony or a hook outside HookHub");
                    }
                    else if (node is AssignmentExpressionSyntax ae &&
                             (ae.IsKind(SyntaxKind.AddAssignmentExpression) || ae.IsKind(SyntaxKind.SubtractAssignmentExpression)))
                    {
                        if (model.GetOperation(ae) is IEventAssignmentOperation ea && ea.EventReference is IEventReferenceOperation er && IsHookType(er.Event.ContainingType))
                            Error(ae, "direct native hook '" + (ea.Adds ? "+=" : "-=") + "' on " + TypeKey(er.Event.ContainingType) + "." + er.Event.Name + " in parts/; use HookHub.AddEvent");
                    }
                }
            }
            foreach (var ps in input.Parts) { cur = ps; DenyScan(ps, Model(ps.Tree)); }
        }

        void Classify(IInvocationOperation op, PartSource ps)
        {
            var m = op.TargetMethod;
            var ct = m.ContainingType;
            string ctKey = ct == null ? "" : TypeKey(ct.OriginalDefinition);
            if (ctKey == PartsPass.HookHubType)
            {
                // review round 3: every HookHub member a part calls has a reviewed role (build/hookhub-api.tsv)
                switch (HubRoleOf(m))
                {
                    case "install": case "install-native": case "reverse": installs.Add((op, ps)); break;
                    case "uninstall": case "uninstall-native": uninstalls.Add((op, ps)); break;
                    case "report": matched.Add((op, ps)); break;
                    case "target": case "event": case "patch": designators.Add((op, ps)); break;
                    default: Error(op.Syntax, "HookHub." + m.Name + " is not in build/hookhub-api.tsv: parts call only the reviewed HookHub members (" + string.Join(", ", hubRole.Keys.OrderBy(x => x, StringComparer.Ordinal)) + ")"); break;
                }
                return;
            }
            if ((m.Name == "AddEventHandler" || m.Name == "RemoveEventHandler") && DerivesFrom(ct, "System.Reflection.EventInfo"))
                Error(op.Syntax, "EventInfo." + m.Name + " in parts/; use HookHub.AddEvent");
            if ((m.MethodKind == MethodKind.EventAdd || m.MethodKind == MethodKind.EventRemove) && IsHookType(ct))
                Error(op.Syntax, "direct native hook call " + TypeKey(ct) + "." + m.Name + " in parts/; use HookHub.AddEvent");
            var key = (m.ReducedFrom ?? m).OriginalDefinition;
            if (!calls.TryGetValue(key, out var list)) calls[key] = list = new List<IInvocationOperation>();
            list.Add(op);
        }

        static bool IsHookType(INamedTypeSymbol t) => t != null && t.Name.StartsWith("Hook_", StringComparison.Ordinal);

        /// <summary>Review round 3 (finding "other public detour APIs are not rejected"; fail closed): every type a part
        /// names, binds or calls into whose namespace is a guarded-namespace (HarmonyLib, MonoMod, and their sub-namespaces)
        /// or whose assembly is a guarded-assembly (0Harmony, MonoMod.*) must be a guarded-type row of
        /// build/partspass-rules.tsv; a member of a type that has guarded-member rows must be one of them. Type arguments,
        /// array elements, `var` and extension methods (their static class) are checked too; nameof(...) is not a use.</summary>
        void CheckGuardedSymbols(PartSource ps, SemanticModel model)
        {
            foreach (var node in ps.Tree.GetRoot().DescendantNodes())
            {
                if (!(node is SimpleNameSyntax) && !(node is BaseObjectCreationExpressionSyntax)) continue;
                var info = model.GetSymbolInfo(node);
                var syms = info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray();
                // review round 4 (finding "a hand-written PatchCounters.Hit"): the build inserts every counter (D-M1-03); any
                // reference to PatchCounters in parts/ (nameof included) fails, so no part advances another method's slot
                foreach (var s in syms)
                    if (InTypeChain(s, PartsPass.CountersType)) Error(node, PartsPass.CountersType + " in parts/: the build inserts every counter (D-M1-03); a hand-written Hit would advance another method's slot");
                if (node.Ancestors().OfType<InvocationExpressionSyntax>().Any(x => x.Expression is IdentifierNameSyntax n && n.Identifier.ValueText == "nameof" && model.GetOperation(x) is INameOfOperation)) continue;
                foreach (var s in syms)
                {
                    CheckGuardedSymbol(s, node, 0);
                    CheckHookHubMember(s, node);
                    CheckInheritedGuardedMember(s, node, model);
                }
            }
        }

        /// <summary>Review round 5 (minor finding "the guarded-member row HashlinkHooks::Instance is never consulted"): a
        /// member reached through a type that has guarded-member rows (`HashlinkHooks.Instance`, `hooks.Logger`) but declared
        /// in a base type (ModCore.Module`1) is checked against the rows of the type it is reached through.</summary>
        void CheckInheritedGuardedMember(ISymbol s, SyntaxNode at, SemanticModel model)
        {
            if (!(s is IMethodSymbol || s is IFieldSymbol || s is IPropertySymbol || s is IEventSymbol) || s.ContainingType == null) return;
            ExpressionSyntax receiver = at.Parent is MemberAccessExpressionSyntax ma && ma.Name == at ? ma.Expression : null;
            if (receiver == null) return;
            var rt = model.GetTypeInfo(receiver).Type as INamedTypeSymbol ?? model.GetSymbolInfo(receiver).Symbol as INamedTypeSymbol;
            if (rt == null) return;
            var key = TypeKey(rt.OriginalDefinition);
            if (!memberRestricted.Contains(key) || SymbolEqualityComparer.Default.Equals(s.ContainingType.OriginalDefinition, rt.OriginalDefinition)) return;
            var name = s is IMethodSymbol mm && mm.AssociatedSymbol != null ? mm.AssociatedSymbol.Name : s.Name;
            if (!ruleSets["guarded-member"].Contains(key + "::" + name))
                Error(at, "guarded member " + key + "." + name + " (declared in " + TypeKey(s.ContainingType.OriginalDefinition) + ") in parts/ (not a guarded-member row of build/partspass-rules.tsv)");
        }

        // ---------------------------------------------------------------- the deny list (D-M1-30; review round 5)
        void Deny(SyntaxNode at, string id, string what) => Error(at, "deny-list " + id + ": " + what + " (build/deny-list.tsv; M1 decision D-M1-30)");

        /// <summary>Types whose members write through a managed reference or pin a managed object (row unsafe-ref).</summary>
        static readonly string[] UnsafeRefTypes =
        {
            "System.Runtime.CompilerServices.Unsafe", "System.Runtime.InteropServices.MemoryMarshal", "System.Runtime.InteropServices.CollectionsMarshal",
            "System.Runtime.InteropServices.GCHandle",
        };
        static readonly string[] HarmonyUninstall = { "Unpatch", "UnpatchSelf", "UnpatchAll", "UnpatchCategory" };
        static readonly string[] HarmonyReverse = { "ReversePatch", "CreateReversePatcher" };
        static readonly string[] PatchInfoTypes = { "HarmonyLib.Patch", "HarmonyLib.Patches", "HarmonyLib.PatchInfo" };
        /// <summary>Reflection APIs that look up methods, members, events, properties or constructors (or create an instance
        /// or a delegate by name): row reflect-install-type / reflect-install-name.</summary>
        static readonly string[] ReflectOwners =
        {
            "System.Type", "System.Reflection.TypeInfo", "System.Reflection.IReflect", "System.Reflection.RuntimeReflectionExtensions",
            "System.Reflection.TypeExtensions", "System.Delegate", "System.Activator", "System.Runtime.CompilerServices.RuntimeHelpers",
        };
        static readonly string[] ReflectNames =
        {
            "GetMethod", "GetMethods", "GetMember", "GetMembers", "GetDefaultMembers", "FindMembers", "InvokeMember", "GetEvent", "GetEvents",
            "GetProperty", "GetProperties", "GetConstructor", "GetConstructors", "GetRuntimeMethod", "GetRuntimeMethods", "GetRuntimeEvent",
            "GetRuntimeEvents", "GetRuntimeProperty", "GetRuntimeProperties", "GetDeclaredMethod", "GetDeclaredMethods", "GetDeclaredEvent",
            "GetDeclaredProperty", "get_DeclaredMethods", "get_DeclaredMembers", "get_DeclaredEvents", "get_DeclaredConstructors",
            "get_DeclaredProperties", "GetInterfaceMap", "CreateDelegate", "CreateInstance", "GetUninitializedObject",
        };
        /// <summary>Names of install members (Harmony, EventInfo, ModCore/HaxeProxy native routes, HookHub, PatchCounters):
        /// a reflection lookup by one of them is row reflect-install-name; so is an event accessor name (add_, remove_,
        /// raise_).</summary>
        static readonly string[] InstallMemberNames =
        {
            "Patch", "Unpatch", "UnpatchSelf", "UnpatchAll", "UnpatchCategory", "PatchAll", "PatchAllUncategorized", "PatchCategory",
            "CreateProcessor", "CreateClassProcessor", "CreateReversePatcher", "ReversePatch", "CreateAndPatchAll", "AddEventHandler",
            "RemoveEventHandler", "GetAddMethod", "GetRemoveMethod", "GetRaiseMethod", "CreateHook", "EnableHook", "AddHook", "RemoveHook",
            "AddEvent", "Matched", "Hit",
        };
        static readonly string[] InstallStrings = { "HarmonyLib.", "MonoMod.", "0Harmony", "TwinCells.Platform." };
        static readonly string[] EventAccessors = { "AddMethod", "RemoveMethod", "RaiseMethod", "GetAddMethod", "GetRemoveMethod", "GetRaiseMethod", "GetOtherMethods" };
        /// <summary>Members of a MethodInfo that only read its metadata (an EventInfo accessor may be used through these).</summary>
        static readonly string[] MethodReads =
        {
            "Name", "IsStatic", "IsPublic", "IsPrivate", "IsFamily", "IsAssembly", "IsVirtual", "IsAbstract", "IsFinal", "IsSpecialName",
            "IsGenericMethod", "ContainsGenericParameters", "DeclaringType", "ReflectedType", "ReturnType", "Attributes", "CallingConvention",
            "MetadataToken", "Module", "CustomAttributes", "GetParameters", "GetMethodBody", "GetCustomAttributes", "GetCustomAttributesData",
            "IsDefined", "ToString", "GetHashCode", "Equals",
            // EventInfo and PropertyInfo metadata; an accessor read here is checked by the event-accessor row where it is used
            "EventHandlerType", "AddMethod", "RemoveMethod", "RaiseMethod", "GetAddMethod", "GetRemoveMethod", "GetRaiseMethod", "PropertyType",
            "CanRead", "CanWrite", "GetIndexParameters", "MemberType",
        };

        static IOperation Strip(IOperation op)
        {
            while (op is IConversionOperation c || op is IParenthesizedOperation) op = op is IConversionOperation cc ? cc.Operand : ((IParenthesizedOperation)op).Operand;
            return op;
        }
        static bool IsHarmony(ITypeSymbol t) => t is INamedTypeSymbol n && DerivesFrom(n, "HarmonyLib.Harmony");
        static bool InNamespace(ITypeSymbol t, string ns)
        {
            var outer = t?.OriginalDefinition; while (outer?.ContainingType != null) outer = outer.ContainingType;
            var n = outer?.ContainingNamespace == null || outer.ContainingNamespace.IsGlobalNamespace ? "" : outer.ContainingNamespace.ToDisplayString();
            return n == ns || n.StartsWith(ns + ".", StringComparison.Ordinal);
        }
        /// <summary>A type through which a hook can be installed or removed: a guarded or restricted type of
        /// build/partspass-rules.tsv (HarmonyLib, MonoMod, ModCore's HashlinkHooks/NativeHooks, HaxeProxyHelper), EventInfo
        /// and its subtypes, a GameProxy Hook_* type, or a TwinCells.Platform type (HookHub, PatchCounters, ModuleHost).</summary>
        bool IsInstallType(ITypeSymbol t)
        {
            if (t is IArrayTypeSymbol a) return IsInstallType(a.ElementType);
            if (!(t is INamedTypeSymbol n)) return false;
            var def = n.OriginalDefinition;
            if (ruleSets["guarded-namespace"].Any(g => InNamespace(def, g))) return true;
            if (def.ContainingAssembly != null && ruleSets["guarded-assembly"].Contains(def.ContainingAssembly.Name)) return true;
            for (var x = def; x != null; x = x.ContainingType) if (ruleSets["restricted-type"].Contains(TypeKey(x))) return true;
            return DerivesFrom(def, "System.Reflection.EventInfo") || IsHookType(def) || InNamespace(def, "TwinCells.Platform");
        }
        // (review round 6: the round-5 ReflectedType, which saw only a typeof or GetType() written at the lookup, is replaced
        // by ReflTargets below)
        /// <summary>Whether a value operation is written or aliased where it stands: an assignment target (simple, compound,
        /// `??=`), an increment, inside the target of a deconstruction, a by-reference argument (ref, out, in or ref readonly
        /// parameter, with or without the keyword), a ref local's initializer, a ref assignment's value, a ref return, an
        /// address-of operand, or either branch of a ref conditional that is one of these.</summary>
        static bool WrittenOrAliased(IOperation op)
        {
            var e = op;
            while (e.Parent is IConditionalOperation co && co.IsRef) e = co;
            while (e.Parent is IParenthesizedOperation) e = e.Parent;
            var p = e.Parent;
            switch (p)
            {
                case ISimpleAssignmentOperation s: return s.Target == e || (s.IsRef && s.Value == e);
                case ICompoundAssignmentOperation c: return c.Target == e;
                case ICoalesceAssignmentOperation ca: return ca.Target == e;
                case IIncrementOrDecrementOperation _: return true;
                case IAddressOfOperation _: return true;
                case IArgumentOperation a: return a.Parameter != null && a.Parameter.RefKind != RefKind.None;
                case IVariableInitializerOperation vi: return vi.Parent is IVariableDeclaratorOperation vd && vd.Symbol.RefKind != RefKind.None;
                case IReturnOperation r: return r.Parent != null && ReturnsByRef(r);
            }
            for (var x = e.Parent; x != null; x = x.Parent)
            {
                if (x is IDeconstructionAssignmentOperation da) return da.Target.DescendantsAndSelf().Contains(e) || da.Target.DescendantsAndSelf().Any(d => d == op);
                if (x is IForEachLoopOperation fl) return fl.LoopControlVariable != null && fl.LoopControlVariable.DescendantsAndSelf().Contains(e);
                if (!(x is ITupleOperation) && !(x is IConversionOperation) && !(x is IParenthesizedOperation)) break;
            }
            return false;
        }
        static bool ReturnsByRef(IReturnOperation r)
        {
            var sem = r.SemanticModel; if (sem == null) return false;
            var m = sem.GetEnclosingSymbol(r.Syntax.SpanStart) as IMethodSymbol;
            return m != null && m.RefKind != RefKind.None;
        }

        /// <summary>The scope-"parts" rows of build/deny-list.tsv on one part tree (byref-value lives in the evaluator).</summary>
        void DenyScan(PartSource ps, SemanticModel model)
        {
            var root = ps.Tree.GetRoot();
            foreach (var node in root.DescendantNodes())
            {
                // symbols: unsafe-ref, monomod, reverse-patch, harmony-uninstall, harmony type arguments (harmony-dispose),
                // HarmonyLib.Patch writes, EventInfo accessors
                if (node is SimpleNameSyntax sn)
                {
                    var info = model.GetSymbolInfo(sn);
                    var syms = info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray();
                    foreach (var s in syms)
                    {
                        var st = s as INamedTypeSymbol ?? s?.ContainingType;
                        for (var x = st; x != null; x = x.ContainingType)
                            if (UnsafeRefTypes.Contains(TypeKey(x.OriginalDefinition))) { Deny(sn, "unsafe-ref", TypeKey(x.OriginalDefinition) + (s is ITypeSymbol ? "" : "." + s.Name) + " (a write through a managed reference)"); break; }
                        if (st != null && InNamespace(st, "MonoMod")) Deny(sn, "monomod", "the MonoMod type " + TypeKey(st.OriginalDefinition));
                        if (s is IMethodSymbol hm && hm.ContainingType != null && IsHarmony(hm.ContainingType))
                        {
                            if (HarmonyReverse.Contains(hm.Name)) Deny(sn, "reverse-patch", "Harmony." + hm.Name + " (a reverse patch detours its stand-in outside HookHub)");
                            if (HarmonyUninstall.Contains(hm.Name)) Deny(sn, "harmony-uninstall", "Harmony." + hm.Name + " (uninstall through HookHub.Unpatch)");
                        }
                        CheckHarmonyTypeArguments(s, sn);
                        if ((s is IPropertySymbol || s is IFieldSymbol) && s.ContainingType != null && PatchInfoTypes.Contains(TypeKey(s.ContainingType.OriginalDefinition)))
                        {
                            ExpressionSyntax e = sn.Parent is MemberAccessExpressionSyntax ma && ma.Name == sn ? ma : (ExpressionSyntax)sn;
                            var op = model.GetOperation(e);
                            if (op != null && WrittenOrAliased(op)) Deny(sn, "harmony-patch-setter", "a write to " + TypeKey(s.ContainingType.OriginalDefinition) + "." + s.Name + " (Harmony's own patch record)");
                        }
                        if ((s is IPropertySymbol || s is IMethodSymbol) && EventAccessors.Contains(s.Name) && s.ContainingType != null && DerivesFrom(s.ContainingType, "System.Reflection.EventInfo"))
                            CheckEventAccessorUse(sn, model);
                        DenySymbol(s, sn);
                        if (s is IPropertySymbol && sn.Parent is MemberAccessExpressionSyntax pma && pma.Name == sn && model.GetOperation(pma) is IPropertyReferenceOperation ppr)
                            CheckAssemblyProperty(ppr, sn);
                    }
                }
                switch (node)
                {
                    case InvocationExpressionSyntax ie when model.GetOperation(ie) is IInvocationOperation inv:
                        CheckDenyInvocation(inv);
                        CheckDenyInvocation6(inv);
                        break;
                    // review round 6 (findings E1-E3, e-makeref-*): __makeref/__refvalue/__reftype/__arglist
                    case MakeRefExpressionSyntax _: case RefValueExpressionSyntax _: case RefTypeExpressionSyntax _:
                        Deny(node, "typed-reference", "'" + Short(node) + "' (a TypedReference writes or reads a variable by reference)");
                        break;
                    case ExpressionSyntax ale when ale.IsKind(SyntaxKind.ArgListExpression):
                        Deny(node, "typed-reference", "__arglist (a variable-argument list read through ArgIterator)");
                        break;
                    case ParameterSyntax ps6 when ps6.Identifier.IsKind(SyntaxKind.ArgListKeyword):
                        Deny(node, "typed-reference", "an __arglist parameter");
                        break;
                    case AttributeSyntax attr:
                        CheckDenyAttribute(attr, model);
                        break;
                    case BaseMethodDeclarationSyntax bm when model.GetDeclaredSymbol(bm) is IMethodSymbol em && em.IsExtern:
                        CheckExtern(em, bm);
                        break;
                    case LocalFunctionStatementSyntax lf when model.GetDeclaredSymbol(lf) is IMethodSymbol lm && lm.IsExtern:
                        CheckExtern(lm, lf);
                        break;
                    case BaseObjectCreationExpressionSyntax oc when model.GetOperation(oc) is IObjectCreationOperation oco && oco.Constructor != null:
                        CheckOpCodeArguments(oco.Constructor, oco.Arguments, oc);
                        break;
                    case AssignmentExpressionSyntax oa when model.GetOperation(oa) is ISimpleAssignmentOperation sao && Strip(sao.Target) is IFieldReferenceOperation ofr &&
                                                             ofr.Field.Name == "opcode" && TypeKey(ofr.Field.Type) == "System.Reflection.Emit.OpCode":
                        if (!DirectOpCode(sao.Value)) Deny(oa, "il-emit", "an OpCode written from '" + Short(oa.Right) + "' (only a direct reviewed OpCodes field, or ?: of two, may be emitted)");
                        break;
                    case AnonymousFunctionExpressionSyntax af:
                        for (var t = model.GetTypeInfo(af).ConvertedType as INamedTypeSymbol; t != null; t = t.BaseType)
                            if (TypeKey(t.OriginalDefinition) == "System.Linq.Expressions.Expression") { Deny(af, "expression-tree", "a lambda converted to an expression tree (its HookHub calls would be data, not installs)"); break; }
                        break;
                    case AssignmentExpressionSyntax asg when model.GetOperation(asg) is IDeconstructionAssignmentOperation da:
                        if (da.Target.DescendantsAndSelf().OfType<IArrayElementReferenceOperation>().Any()) Deny(asg, "deconstruct-element", "a deconstruction assignment into an array element");
                        break;
                    case ForEachVariableStatementSyntax fv when model.GetOperation(fv) is IForEachLoopOperation fl:
                        if (fl.LoopControlVariable != null && fl.LoopControlVariable.DescendantsAndSelf().OfType<IArrayElementReferenceOperation>().Any()) Deny(fv, "deconstruct-element", "a foreach deconstruction into an array element");
                        break;
                    case UsingStatementSyntax us when model.GetOperation(us) is IUsingOperation uo:
                        if (UsingResources(uo.Resources).Any(IsHarmony)) Deny(us, "harmony-dispose", "a Harmony as a using resource (Dispose = UnpatchSelf)");
                        break;
                    case LocalDeclarationStatementSyntax ld when !ld.UsingKeyword.IsKind(SyntaxKind.None):
                        if (ld.Declaration.Variables.Any(v => model.GetDeclaredSymbol(v) is ILocalSymbol ls && IsHarmony(ls.Type))) Deny(ld, "harmony-dispose", "a Harmony as a using declaration (Dispose = UnpatchSelf)");
                        break;
                }
                if (node is ExpressionSyntax ex)
                {
                    // review round 6 (findings E16, E17, e-dispose-*; fail closed): a Harmony value is used only as a Harmony
                    // (HarmonyValueUse), and no type is built from Harmony (an array, a generic argument of any type or method)
                    var op = model.GetOperation(ex);
                    if (op != null && IsHarmony(op.Type) && !(op is IConversionOperation hc && IsHarmony(hc.Operand?.Type)))
                    {
                        var bad = HarmonyValueUse(op, 0);
                        if (bad != null) Deny(ex, "harmony-dispose", "a Harmony " + bad + " (only a HookHub or Harmony-typed argument, a Harmony store or load, a reference comparison or a Harmony member; IDisposable.Dispose = UnpatchSelf)");
                    }
                    var ti = model.GetTypeInfo(ex);
                    foreach (var t in new[] { ti.Type, ti.ConvertedType })
                        if (BuiltFromHarmony(t, 0)) { Deny(ex, "harmony-dispose", "the type " + TypeKey(t) + " is built from Harmony (an array element or a type argument can reach IDisposable.Dispose = UnpatchSelf)"); break; }
                    if (model.GetSymbolInfo(ex).Symbol is IMethodSymbol gm && gm.IsGenericMethod && gm.TypeArguments.Any(a => IsHarmony(a) || BuiltFromHarmony(a, 0)))
                        Deny(ex, "harmony-dispose", "a Harmony as a type argument of " + Describe(gm) + " (a generic can reach IDisposable.Dispose = UnpatchSelf)");
                    // a string constant naming an install type or a banned framework type (reflection by name; review round 6:
                    // also the restricted types, the banned framework types, String's internal fields and the exact simple names
                    // of the install types)
                    var cvv = model.GetConstantValue(ex);
                    if (cvv.HasValue && cvv.Value is string str && !(ex.Parent is ExpressionSyntax pe && model.GetConstantValue(pe).HasValue) && !IsConstDeclarator(ex, model))
                    {
                        var hit = InstallStrings.Concat(ruleSets["restricted-type"]).FirstOrDefault(x => str.IndexOf(x, StringComparison.Ordinal) >= 0) ??
                                  BannedStrings.FirstOrDefault(x => str.IndexOf(x, StringComparison.Ordinal) >= 0) ?? ExactBannedStrings.FirstOrDefault(x => str == x);
                        if (hit != null && !IsFileMatchesFile(ex, str, model)) Deny(ex, "reflect-install-string", "the string \"" + (str.Length > 60 ? str.Substring(0, 60) + "..." : str) + "\" names an install-capable or banned type or member (" + hit + ")");
                    }
                }
            }
            // review round 6: no type in parts/ derives from Harmony (its `this` would be a Harmony that HarmonyValueUse cannot see)
            foreach (var cd in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                if (model.GetDeclaredSymbol(cd) is INamedTypeSymbol nt && nt.BaseType != null && IsHarmony(nt.BaseType))
                    Deny(cd, "harmony-dispose", "the type " + TypeKey(nt) + " derives from Harmony");
        }

        /// <summary>M1 B6a (D-M1-08, the first FileMatches conversion, part 09 ChainCache.cs:133): the DCCM file pin check of a
        /// part names its file, `TwinCells.Startup.EnvironmentPins.FileMatches("0Harmony.dll")` (G-PARITY's CheckFilePin
        /// form). Such a string is no install string when it is exactly a reviewed filematches-file row of
        /// build/partspass-rules.tsv (the file names of EnvironmentPins.PinnedFiles) and the one, direct, constant argument of
        /// that static method; anywhere else (a local, a field, another method, a concatenation) the deny row holds.</summary>
        bool IsFileMatchesFile(ExpressionSyntax e, string str, SemanticModel model) =>
            ruleSets["filematches-file"].Contains(str) && e.Parent is ArgumentSyntax a && a.NameColon == null && a.RefKindKeyword.IsKind(SyntaxKind.None) &&
            a.Parent is ArgumentListSyntax al && al.Arguments.Count == 1 && al.Parent is InvocationExpressionSyntax inv &&
            model.GetSymbolInfo(inv).Symbol is IMethodSymbol fm && fm.IsStatic && fm.Name == "FileMatches" && fm.Parameters.Length == 1 &&
            fm.Parameters[0].Type.SpecialType == SpecialType.System_String && fm.ContainingType != null &&
            TypeKey(fm.ContainingType) == "TwinCells.Startup.EnvironmentPins";

        static bool IsConstDeclarator(ExpressionSyntax e, SemanticModel model) =>
            e.Parent is EqualsValueClauseSyntax ev && ev.Parent is VariableDeclaratorSyntax vdc && model.GetDeclaredSymbol(vdc) is ISymbol vs &&
            ((vs is IFieldSymbol vf && vf.IsConst) || (vs is ILocalSymbol vl && vl.IsConst));

        static IEnumerable<ITypeSymbol> UsingResources(IOperation res)
        {
            if (res is IVariableDeclarationGroupOperation g) return g.Declarations.SelectMany(d => d.Declarators).Select(d => d.Symbol.Type);
            if (res is IVariableDeclarationOperation d1) return d1.Declarators.Select(d => d.Symbol.Type);
            return res == null ? Enumerable.Empty<ITypeSymbol>() : new[] { Strip(res)?.Type };
        }

        /// <summary>harmony-dispose: a Harmony as the type argument of a type parameter with an interface constraint (a
        /// generic method could dispose it through IDisposable).</summary>
        void CheckHarmonyTypeArguments(ISymbol s, SyntaxNode at)
        {
            IEnumerable<(ITypeSymbol Arg, ITypeParameterSymbol Par)> pairs = Enumerable.Empty<(ITypeSymbol, ITypeParameterSymbol)>();
            if (s is IMethodSymbol m && m.IsGenericMethod) pairs = m.TypeArguments.Zip(m.TypeParameters, (a, p) => (a, p));
            else if (s is INamedTypeSymbol nt && nt.IsGenericType) pairs = nt.TypeArguments.Zip(nt.TypeParameters, (a, p) => (a, p));
            foreach (var (a, p) in pairs)
                if (IsHarmony(a) && p.ConstraintTypes.Any(c => c.TypeKind == TypeKind.Interface || c.TypeKind == TypeKind.TypeParameter))
                { Deny(at, "harmony-dispose", "a Harmony as the type argument of " + p.Name + " (constrained to an interface)"); return; }
        }

        /// <summary>event-accessor: an EventInfo accessor method may only be read (a null test, or a member that reads its
        /// metadata: IsStatic, GetMethodBody, Name, ...); invoking it, turning it into a delegate, storing, passing or returning
        /// it installs a native hook outside HookHub.</summary>
        void CheckEventAccessorUse(SimpleNameSyntax sn, SemanticModel model)
        {
            ExpressionSyntax e = sn.Parent is MemberAccessExpressionSyntax ma && ma.Name == sn ? ma : sn.Parent is MemberBindingExpressionSyntax mb && mb.Name == sn ? (ExpressionSyntax)mb : sn;
            if (e.Parent is InvocationExpressionSyntax call && call.Expression == e) e = call;
            if (e.Ancestors().OfType<InvocationExpressionSyntax>().Any(x => x.Expression is IdentifierNameSyntax n && n.Identifier.ValueText == "nameof")) return;
            var op = model.GetOperation(e);
            if (op == null) return;
            if (!ReadOnlyUse(op, 0)) Deny(sn, "event-accessor", "EventInfo." + sn.Identifier.ValueText + " used other than by a read of its metadata (an accessor invoked, made a delegate, stored, passed or returned installs outside HookHub)");
        }

        /// <summary>Whether a reflection result (a MethodInfo, EventInfo, PropertyInfo or MemberInfo) is only read where it
        /// stands: a null test, a member that reads metadata (MethodReads), `?.` to such a member, `??` whose result is only
        /// read, or a local initialised with it whose every use is such a read (one local level per step, the SRC shape-check
        /// form `var add = typeof(HookMiniMap).GetMethod(name, flags); if (add == null || !Ok(add.GetMethodBody()...))`).
        /// Invoking it, making a delegate of it, storing it in a field or a parameter, passing or returning it is no read.</summary>
        bool ReadOnlyUse(IOperation op, int depth)
        {
            if (op == null || depth > 4) return false;
            var at = op;
            while (at.Parent is IConversionOperation || at.Parent is IParenthesizedOperation) at = at.Parent;
            switch (at.Parent)
            {
                case IPropertyReferenceOperation pr when pr.Instance == at: return MethodReads.Contains(pr.Property.Name);
                case IInvocationOperation iv when iv.Instance == at: return MethodReads.Contains(iv.TargetMethod.Name);
                case IBinaryOperation bo: return bo.OperatorKind == BinaryOperatorKind.Equals || bo.OperatorKind == BinaryOperatorKind.NotEquals;
                case IIsPatternOperation _: case IIsTypeOperation _: return true;
                case ICoalesceOperation co when co.Value == at: return ReadOnlyUse(co, depth + 1);
                case IConditionalAccessOperation ca when ca.Operation == at:
                    {
                        var first = ca.WhenNotNull.DescendantsAndSelf().FirstOrDefault(x => (x is IPropertyReferenceOperation pr2 && pr2.Instance is IConditionalAccessInstanceOperation) ||
                                                                                         (x is IInvocationOperation iv2 && iv2.Instance is IConditionalAccessInstanceOperation));
                        return first is IPropertyReferenceOperation fp ? MethodReads.Contains(fp.Property.Name) : first is IInvocationOperation fi && MethodReads.Contains(fi.TargetMethod.Name);
                    }
                case IVariableInitializerOperation vi when vi.Parent is IVariableDeclaratorOperation vd && vd.Symbol.RefKind == RefKind.None:
                    {
                        var body = BodyOperation(vd.Syntax);
                        if (body == null) return false;
                        foreach (var r in body.Descendants().OfType<ILocalReferenceOperation>().Where(r => SymbolEqualityComparer.Default.Equals(r.Local, vd.Symbol)))
                        {
                            if (r.Parent is ISimpleAssignmentOperation sa && sa.Target == r) continue;   // a reassignment of the local is checked by its own value
                            if (!ReadOnlyUse(r, depth + 1)) return false;
                        }
                        return true;
                    }
            }
            return false;
        }

        /// <summary>Invocation rows: harmony-dispose (Dispose of a Harmony), expression-tree (a System.Linq.Expressions
        /// factory by member name), reflect-install-type and reflect-install-name (reflection lookups).</summary>
        void CheckDenyInvocation(IInvocationOperation inv)
        {
            var m = inv.TargetMethod;
            if (m.Name == "Dispose" && inv.Instance != null && IsHarmony(Strip(inv.Instance)?.Type)) Deny(inv.Syntax, "harmony-dispose", "Dispose of a Harmony (= UnpatchSelf)");
            var owner = m.ContainingType == null ? "" : TypeKey(m.ContainingType.OriginalDefinition);
            if (owner == "System.Linq.Expressions.Expression" && (m.Name == "Call" || m.Name == "Property" || m.Name == "Field" || m.Name == "PropertyOrField") && m.Parameters.Any(p => p.Type.SpecialType == SpecialType.System_String))
                Deny(inv.Syntax, "expression-tree", "Expression." + m.Name + " by member name (reflection by string)");
            if (!ReflectOwners.Contains(owner) || !ReflectNames.Contains(m.Name)) return;
            if (owner == "System.Delegate" && m.Name != "CreateDelegate") return;
            // the type looked into: the receiver, the first argument of an extension, or a Type argument (CreateDelegate's
            // target, Activator.CreateInstance, GetUninitializedObject)
            var typeOps = new List<IOperation>();
            if (inv.Instance != null) typeOps.Add(inv.Instance);
            foreach (var a in inv.Arguments) if (a.Value?.Type != null && TypeKey(a.Value.Type) == "System.Type") typeOps.Add(a.Value);
            // a lookup whose result is only read (the SRC shape checks: `typeof(HookMiniMap).GetMethod(name, flags)` then
            // `add == null || ...add.GetMethodBody()`) installs nothing; InvokeMember, CreateDelegate, CreateInstance and
            // GetUninitializedObject always count
            bool lookupOnly = m.Name.StartsWith("Get", StringComparison.Ordinal) || m.Name.StartsWith("get_", StringComparison.Ordinal) || m.Name == "FindMembers";
            // review round 6: the reflected type through ReflTargets (a local, a static readonly field, ?:/??, a helper
            // parameter's call sites), not only a typeof or GetType() written at the lookup
            bool hitType = false;
            foreach (var t in typeOps)
            {
                foreach (var (rt, _, _) in ReflTargets(t, 0))
                    if (rt != null && IsInstallType(rt) && !(lookupOnly && ReadOnlyUse(inv, 0)))
                    { Deny(inv.Syntax, "reflect-install-type", "reflection " + m.Name + " on " + TypeKey(rt) + " (an install-capable type) whose result is used other than by a read of its metadata"); hitType = true; break; }
                if (hitType) break;
            }
            foreach (var a in inv.Arguments)
            {
                if (a.Parameter == null || a.Parameter.Type.SpecialType != SpecialType.System_String) continue;
                var cv = a.Value?.ConstantValue;
                if (cv == null || !cv.Value.HasValue || !(cv.Value.Value is string name)) continue;
                if (InstallMemberNames.Contains(name) || name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal) || name.StartsWith("raise_", StringComparison.Ordinal))
                { Deny(inv.Syntax, "reflect-install-name", "reflection " + m.Name + " by the install member name \"" + name + "\""); break; }
            }
        }

        // ---------------------------------------------------------------- the deny list, review round 6 (D-M1-30)
        /// <summary>typed-reference: types whose every use in parts/ is a hit (__makeref, __refvalue, __reftype and __arglist
        /// are syntax kinds; DenyScan).</summary>
        static readonly string[] TypedRefTypes = { "System.TypedReference", "System.ArgIterator", "System.RuntimeArgumentHandle" };
        /// <summary>pinvoke: the Marshal members SRC uses (reads of native memory: CoopFrameFix/HotPaths.cs:275-341,
        /// CoopOpt/OptHostMobs.cs:105, CoopDownedAnchorFix/DownedAnchorPatch.cs:131-132). Every other Marshal member (Copy,
        /// Write*, StructureToPtr, PtrToStructure, GetDelegateForFunctionPointer, ...) and the native-library types are hits.</summary>
        static readonly string[] MarshalReads = { "ReadByte", "ReadInt16", "ReadInt32", "ReadInt64", "ReadIntPtr" };
        static readonly string[] PInvokeTypes = { "System.Runtime.InteropServices.NativeLibrary", "System.Runtime.InteropServices.NativeMemory", "System.Runtime.InteropServices.ComWrappers" };
        static readonly string[] PInvokeAttributes =
        {
            "System.Runtime.InteropServices.DllImportAttribute", "System.Runtime.InteropServices.LibraryImportAttribute", "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
            "System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute", "System.Runtime.InteropServices.SuppressGCTransitionAttribute",
            "System.Runtime.InteropServices.UnmanagedFunctionPointerAttribute",
        };
        const string UnsafeAccessorAttr = "System.Runtime.CompilerServices.UnsafeAccessorAttribute";
        const string UnsafeAccessorTypeAttr = "System.Runtime.CompilerServices.UnsafeAccessorTypeAttribute";
        /// <summary>il-emit: the System.Reflection.Emit.OpCodes fields the 183 SRC sources name (emitted or compared; every
        /// `OpCodes.X` of SRC). Every other opcode (Stelem*, Stsfld, Ldsflda, Ldflda, Ldelema, Stind_Ref, Stobj, Cpblk,
        /// Initblk, Mkrefany, Refanyval, Localloc, ...) is a hit.</summary>
        static readonly string[] OpCodesReviewed =
        {
            "Beq", "Beq_S", "Blt", "Blt_S", "Box", "Br", "Brfalse", "Brfalse_S", "Brtrue", "Call", "Calli", "Callvirt", "Castclass", "Conv_I", "Dup", "Isinst",
            "Ldarg", "Ldarg_0", "Ldarg_1", "Ldarg_2", "Ldarg_3", "Ldc_I4", "Ldc_I4_0", "Ldc_I4_1", "Ldc_I4_4", "Ldc_I8", "Ldelem_Ref", "Ldfld", "Ldftn", "Ldloc",
            "Ldloc_0", "Ldloc_1", "Ldloc_2", "Ldloc_3", "Ldloc_S", "Ldloca", "Ldloca_S", "Ldnull", "Ldsfld", "Newobj", "Nop", "Pop", "Ret", "Stfld", "Stind_I4",
            "Stind_R8", "Stloc", "Stloc_S", "Throw", "Unbox", "Unbox_Any",
        };
        /// <summary>expression-tree: the System.Linq.Expressions factory members SRC uses (read-only trees,
        /// CoopDiag/CoopDiagSnapshot.cs:25, CoopPartyHud/CoopPartyHudPatch.cs:253-259) and Compile; any other member
        /// (Assign, the *Assign nodes, ArrayAccess, Call, MakeIndex, Block, ...) is a hit.</summary>
        static readonly string[] ExpressionReviewed = { "Lambda", "Field", "Property", "Parameter", "Invoke", "Convert", "Constant", "Compile" };
        /// <summary>reflect-field: lookups that return fields (or members, which include fields).</summary>
        static readonly string[] FieldLookupNames =
        {
            "GetField", "GetFields", "GetRuntimeField", "GetRuntimeFields", "GetDeclaredField", "get_DeclaredFields", "GetMember", "GetMembers", "GetDefaultMembers",
            "FindMembers", "InvokeMember", "get_DeclaredMembers", "GetMemberWithSameMetadataDefinitionAs",
        };
        /// <summary>reflect-assembly: enumerations and instance creation of an Assembly, and the Module members that resolve
        /// or enumerate.</summary>
        static readonly string[] AssemblyEnumNames = { "GetTypes", "GetExportedTypes", "get_DefinedTypes", "get_ExportedTypes", "GetForwardedTypes", "get_Modules", "GetModules", "GetLoadedModules", "get_ManifestModule", "GetModule", "CreateInstance" };
        static readonly string[] ModuleResolveNames = { "ResolveField", "ResolveMember", "ResolveMethod", "ResolveType", "ResolveString", "ResolveSignature", "GetField", "GetFields", "GetMethod", "GetMethods", "GetType", "GetTypes", "FindTypes" };
        /// <summary>Members of System.Type that compare or name a type (an install-capable Type may be used through them).</summary>
        static readonly string[] TypeCompareNames = { "IsAssignableFrom", "IsAssignableTo", "IsSubclassOf", "IsInstanceOfType", "Equals", "IsEquivalentTo", "op_Equality", "op_Inequality" };
        static readonly string[] TypeNameReads = { "Name", "FullName", "Namespace" };
        /// <summary>reflect-install-string (review round 6, minor finding E11 and the gate lens): strings naming the banned
        /// framework types or String's internal fields, and the exact simple names of the install types (an enumeration
        /// filter `x.Name == "Harmony"`).</summary>
        static readonly string[] BannedStrings =
        {
            "System.Runtime.CompilerServices.Unsafe", "System.Runtime.InteropServices.MemoryMarshal", "System.Runtime.InteropServices.CollectionsMarshal",
            "System.Runtime.InteropServices.GCHandle", "System.Runtime.InteropServices.NativeLibrary", "System.Runtime.InteropServices.NativeMemory",
            "System.Runtime.InteropServices.Marshal", "System.TypedReference", "System.ArgIterator", "System.Linq.Expressions.", "System.Reflection.Emit.",
            "_firstChar", "_stringLength", "m_firstChar", "m_stringLength",
        };
        static readonly string[] ExactBannedStrings =
        {
            "Harmony", "PatchProcessor", "PatchClassProcessor", "ReversePatcher", "HarmonyMethod", "PatchInfo", "Patches", "HookHub", "PatchCounters", "ModuleHost",
            "Unsafe", "MemoryMarshal", "CollectionsMarshal", "GCHandle", "NativeLibrary", "TypedReference",
        };

        /// <summary>Symbol rows of review round 6: typed-reference (TypedReference, ArgIterator, RuntimeArgumentHandle),
        /// pinvoke (NativeLibrary, NativeMemory, ComWrappers, every Marshal member except the reads), il-emit (an OpCodes
        /// field outside the reviewed SRC set), expression-tree (a System.Linq.Expressions method outside the reviewed set).</summary>
        void DenySymbol(ISymbol s, SimpleNameSyntax at)
        {
            var st = s as INamedTypeSymbol ?? s?.ContainingType;
            for (var x = st; x != null; x = x.ContainingType)
            {
                var k = TypeKey(x.OriginalDefinition);
                if (TypedRefTypes.Contains(k)) { Deny(at, "typed-reference", k + (s is ITypeSymbol ? "" : "." + s.Name) + " (a TypedReference writes a variable by reference)"); break; }
                if (PInvokeTypes.Contains(k)) { Deny(at, "pinvoke", k + (s is ITypeSymbol ? "" : "." + s.Name) + " (native code or native memory outside the reviewed reads)"); break; }
            }
            if (st == null || s is ITypeSymbol) return;
            var owner = TypeKey(st.OriginalDefinition);
            if (owner == "System.Runtime.InteropServices.Marshal" && !MarshalReads.Contains(s.Name))
                Deny(at, "pinvoke", "Marshal." + s.Name + " (only the reviewed reads " + string.Join("/", MarshalReads) + " of native memory)");
            if (owner == "System.Reflection.Emit.OpCodes" && s is IFieldSymbol && !OpCodesReviewed.Contains(s.Name))
                Deny(at, "il-emit", "OpCodes." + s.Name + " (not an opcode the SRC sources use; build/deny-list.tsv names the reviewed set)");
            if (s is IMethodSymbol em && InNamespace(st, "System.Linq.Expressions") && !(em.MethodKind == MethodKind.Ordinary && ExpressionReviewed.Contains(em.Name) &&
                (owner == "System.Linq.Expressions.Expression" || owner == "System.Linq.Expressions.Expression`1" || owner == "System.Linq.Expressions.LambdaExpression")))
                Deny(at, "expression-tree", "the System.Linq.Expressions member " + owner + "." + s.Name + " (only the reviewed read-only factories " + string.Join("/", ExpressionReviewed) + ")");
        }

        /// <summary>Attributes: unsafe-accessor ([UnsafeAccessor] only with a reviewed row; [UnsafeAccessorType] never) and
        /// pinvoke (DllImport, LibraryImport, UnmanagedCallersOnly, ...).</summary>
        void CheckDenyAttribute(AttributeSyntax attr, SemanticModel model)
        {
            var at = (model.GetSymbolInfo(attr).Symbol as IMethodSymbol)?.ContainingType;
            if (at == null) return;
            var k = TypeKey(at.OriginalDefinition);
            if (PInvokeAttributes.Contains(k)) { Deny(attr, "pinvoke", "[" + at.Name + "] (a call into native code outside HookHub)"); return; }
            if (k == UnsafeAccessorTypeAttr) { Deny(attr, "unsafe-accessor", "[UnsafeAccessorType] (a by-name accessor of an unnamed type)"); return; }
            if (k != UnsafeAccessorAttr) return;
            var method = attr.Parent?.Parent is MethodDeclarationSyntax md ? model.GetDeclaredSymbol(md) as IMethodSymbol : attr.Parent?.Parent is LocalFunctionStatementSyntax lfs ? model.GetDeclaredSymbol(lfs) as IMethodSymbol : null;
            var data = method?.GetAttributes().FirstOrDefault(a => a.AttributeClass != null && TypeKey(a.AttributeClass.OriginalDefinition) == UnsafeAccessorAttr);
            if (method == null || data == null || data.ConstructorArguments.Length != 1) { Deny(attr, "unsafe-accessor", "[UnsafeAccessor] on something other than an extern method"); return; }
            var kindValue = data.ConstructorArguments[0].Value;
            var kindName = data.ConstructorArguments[0].Type is INamedTypeSymbol kt ? kt.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, kindValue))?.Name : null;
            var nameArg = data.NamedArguments.FirstOrDefault(a => a.Key == "Name");
            var name = nameArg.Key != null && nameArg.Value.Value is string nv ? nv : method.Name;
            var target = kindName == "Constructor" ? method.ReturnType : method.Parameters.FirstOrDefault()?.Type;
            var key = TypeKey(target) + "|" + kindName + "|" + name;
            var sensitive = target == null ? "no target" : SensitiveReflType(target, false, false);
            if (sensitive != null || !ruleSets["unsafe-accessor"].Contains(key))
                Deny(attr, "unsafe-accessor", "[UnsafeAccessor] " + key + (sensitive != null ? " reaches " + sensitive : "") + " (only a reviewed unsafe-accessor row of build/partspass-rules.tsv: a by-reference accessor writes any field)");
        }

        /// <summary>pinvoke: an extern method is an [UnsafeAccessor] (checked by its row) or a call into native code.</summary>
        void CheckExtern(IMethodSymbol m, SyntaxNode at)
        {
            if (m.GetAttributes().Any(a => a.AttributeClass != null && TypeKey(a.AttributeClass.OriginalDefinition) == UnsafeAccessorAttr)) return;
            Deny(at, "pinvoke", "the extern method " + Describe(m) + " (native code outside HookHub)");
        }

        /// <summary>il-emit: an OpCode passed to ILGenerator.Emit/EmitCall/EmitCalli or to a CodeInstruction constructor is a
        /// direct reviewed OpCodes field (or `c ? OpCodes.A : OpCodes.B`, the SRC shape at CoopSyncFixes.cs:512 and
        /// ShrineLateDeathPatch.Native.cs:39); an unmanaged EmitCalli is a hit.</summary>
        void CheckOpCodeArguments(IMethodSymbol m, IEnumerable<IArgumentOperation> args, SyntaxNode at)
        {
            foreach (var a in args)
                if (a.Parameter != null && TypeKey(a.Parameter.Type) == "System.Reflection.Emit.OpCode" && !DirectOpCode(a.Value))
                    Deny(at, "il-emit", "an OpCode from '" + Short(a.Value.Syntax) + "' passed to " + Describe(m) + " (only a direct reviewed OpCodes field, or ?: of two, may be emitted)");
        }
        static bool DirectOpCode(IOperation v)
        {
            v = Strip(v);
            if (v is IConditionalOperation co && co.WhenFalse != null) return DirectOpCode(co.WhenTrue) && DirectOpCode(co.WhenFalse);
            // the opcode of an instruction a transpiler received (SRC CoopInventoryFix/InventorySlotPatch.cs:109 clones a
            // load): it comes from the original method's IL, or was written from a reviewed field (the assignment rule)
            if (v is IFieldReferenceOperation cf && cf.Field.Name == "opcode" && cf.Field.ContainingType != null && TypeKey(cf.Field.ContainingType) == "HarmonyLib.CodeInstruction") return true;
            return v is IFieldReferenceOperation f && TypeKey(f.Field.ContainingType) == "System.Reflection.Emit.OpCodes" && OpCodesReviewed.Contains(f.Field.Name);
        }

        /// <summary>Invocation rows of review round 6: il-emit (Emit arguments, unmanaged EmitCalli), reflect-field (field
        /// lookups on a sensitive type, non-public lookups on String/Object/Array, FieldInfo.SetValue on a sensitive target),
        /// reflect-assembly (enumerations of this assembly or an install-capable one).</summary>
        void CheckDenyInvocation6(IInvocationOperation inv)
        {
            var m = inv.TargetMethod;
            var owner = m.ContainingType == null ? "" : TypeKey(m.ContainingType.OriginalDefinition);
            if (owner == "System.Reflection.Emit.ILGenerator" && m.Name.StartsWith("Emit", StringComparison.Ordinal))
            {
                CheckOpCodeArguments(m, inv.Arguments, inv.Syntax);
                if (m.Name == "EmitCalli" && m.Parameters.Any(p => TypeKey(p.Type) == "System.Runtime.InteropServices.CallingConvention"))
                    Deny(inv.Syntax, "il-emit", "an unmanaged EmitCalli (a call into native code)");
            }
            // reflect-field: a lookup on a sensitive type
            if (ReflectOwners.Contains(owner) && (FieldLookupNames.Contains(m.Name) || ReflectNames.Contains(m.Name)))
            {
                var recv = inv.Instance ?? (m.IsExtensionMethod || owner == "System.Reflection.RuntimeReflectionExtensions" || owner == "System.Reflection.TypeExtensions" ? inv.Arguments.FirstOrDefault()?.Value : null);
                foreach (var (t, closure, fromGetType) in ReflTargets(recv, 0))
                {
                    var why = SensitiveReflType(t, closure, fromGetType);
                    if (why == null) continue;
                    bool core = t != null && (t is IArrayTypeSymbol || t.SpecialType == SpecialType.System_String || t.SpecialType == SpecialType.System_Object || TypeKey(t) == "System.Array");
                    if (FieldLookupNames.Contains(m.Name))
                    {
                        // review round 6: SRC reads one field of an install-capable type (typeof(HashlinkHooks).GetField("managers"),
                        // CoopOpt OptHost.cs:454, OptMinimap.cs:417): a reflect-field-read row of build/partspass-rules.tsv
                        var name = m.Name == "GetField" || m.Name == "GetRuntimeField" || m.Name == "GetDeclaredField" ? ConstArg(inv, SpecialType.System_String) : null;
                        if (t != null && !core && name != null && ruleSets["reflect-field-read"].Contains(TypeKey(t) + "::" + name)) continue;
                        // a part's own non-array field by its constant name (SRC CoopSyncFixes.cs:343-345 binds the CsfBoxes boxes
                        // for emitted IL): D-M1-23 extracts from (c) array fields only, so only those (and an enumeration or a
                        // computed name, which can reach them) are hits
                        if (t is INamedTypeSymbol pnt && IsPartType(pnt) && !IsInstallType(pnt) && name != null &&
                            pnt.GetMembers(name).OfType<IFieldSymbol>().Any() && pnt.GetMembers(name).OfType<IFieldSymbol>().All(f => !(f.Type is IArrayTypeSymbol))) continue;
                        Deny(inv.Syntax, "reflect-field", "reflection " + m.Name + " on " + why + " (a field write by reflection changes a value the extraction read, an interned string, a closure or Harmony's records)");
                        break;
                    }
                    if (core && !PublicLookup(inv)) { Deny(inv.Syntax, "reflect-field", "a non-public reflection " + m.Name + " on " + why + " (its internals write strings and arrays)"); break; }
                }
            }
            // reflect-field: FieldInfo/PropertyInfo.SetValue(Direct) on a sensitive object
            if ((m.Name == "SetValue" || m.Name == "SetValueDirect") && m.ContainingType != null && (DerivesFrom(m.ContainingType, "System.Reflection.FieldInfo") || DerivesFrom(m.ContainingType, "System.Reflection.PropertyInfo")))
            {
                var target = inv.Arguments.FirstOrDefault(a => a.Parameter != null && a.Parameter.Ordinal == 0)?.Value;
                var why = SensitiveObject(target);
                if (why != null) Deny(inv.Syntax, "reflect-field", m.ContainingType.Name + "." + m.Name + " on " + why + " (a reflective write into a string, an array, a closure, a part or an install-capable object)");
            }
            // reflect-assembly
            if (owner == "System.Reflection.Assembly" && AssemblyEnumNames.Contains(m.Name))
            {
                var why = SensitiveAssembly(inv.Instance, 0);
                if (why != null) Deny(inv.Syntax, "reflect-assembly", "Assembly." + m.Name + " on " + why + " (reaches HookHub, Harmony or a part's internals by enumeration)");
            }
            if (owner == "System.Reflection.Module" && ModuleResolveNames.Contains(m.Name))
            {
                var why = SensitiveModule(inv.Instance, 0);
                if (why != null) Deny(inv.Syntax, "reflect-assembly", "Module." + m.Name + " on " + why + " (reaches HookHub, Harmony or a part's internals by token or enumeration)");
            }
        }
        /// <summary>Assembly properties that enumerate (DefinedTypes, ExportedTypes, Modules, ManifestModule): DenyScan.</summary>
        void CheckAssemblyProperty(IPropertyReferenceOperation pr, SyntaxNode at)
        {
            var owner = pr.Property.ContainingType == null ? "" : TypeKey(pr.Property.ContainingType.OriginalDefinition);
            if (owner == "System.Reflection.Assembly" && AssemblyEnumNames.Contains("get_" + pr.Property.Name))
            {
                var why = SensitiveAssembly(pr.Instance, 0);
                if (why != null) Deny(at, "reflect-assembly", "Assembly." + pr.Property.Name + " on " + why + " (reaches HookHub, Harmony or a part's internals by enumeration)");
            }
            if (owner == "System.Reflection.TypeInfo" && FieldLookupNames.Contains("get_" + pr.Property.Name))
                foreach (var (t, closure, fromGetType) in ReflTargets(pr.Instance, 0))
                {
                    var why = SensitiveReflType(t, closure, fromGetType);
                    if (why != null) { Deny(at, "reflect-field", "TypeInfo." + pr.Property.Name + " on " + why); break; }
                }
        }

        static string ConstArg(IInvocationOperation inv, SpecialType type)
        {
            var a = inv.Arguments.FirstOrDefault(x => x.Parameter != null && x.Parameter.Type.SpecialType == type);
            return a?.Value?.ConstantValue.HasValue == true ? a.Value.ConstantValue.Value as string : null;
        }
        /// <summary>A lookup that sees public members only: no BindingFlags parameter (GetMethod(name), GetMethod(name,
        /// types)), or a constant BindingFlags without NonPublic; the Runtime*/Declared*/FindMembers/InvokeMember forms see
        /// non-public members.</summary>
        static bool PublicLookup(IInvocationOperation inv)
        {
            var n = inv.TargetMethod.Name;
            if (n.StartsWith("GetRuntime", StringComparison.Ordinal) || n.StartsWith("get_Declared", StringComparison.Ordinal) || n.StartsWith("GetDeclared", StringComparison.Ordinal) || n == "FindMembers" || n == "InvokeMember") return false;
            var flags = inv.Arguments.FirstOrDefault(a => a.Parameter != null && TypeKey(a.Parameter.Type) == "System.Reflection.BindingFlags");
            if (flags == null || flags.ArgumentKind == ArgumentKind.DefaultValue) return true;
            var cv = flags.Value?.ConstantValue;
            return cv != null && cv.Value.HasValue && (Convert.ToInt64(cv.Value.Value, CultureInfo.InvariantCulture) & 0x20) == 0;
        }

        /// <summary>The types a reflection receiver looks into: typeof(X); x.GetType() (fromGetType: the static type of x is
        /// a lower bound, so System.Object says nothing); GetTypeInfo/AsType; a delegate's Target.GetType() or
        /// Method.DeclaringType (closure); through a local with one initializer and no other write, a static readonly field
        /// with an initializer, and both branches of ?: and ??. Empty when computed otherwise (the accepted residual).</summary>
        IEnumerable<(ITypeSymbol Type, bool Closure, bool FromGetType)> ReflTargets(IOperation e, int depth)
        {
            var list = new List<(ITypeSymbol, bool, bool)>();
            e = Strip(e);
            if (e == null || depth > 5) return list;
            if (e is ITypeOfOperation to) list.Add((to.TypeOperand, false, false));
            else if (e is IInvocationOperation inv)
            {
                if (inv.TargetMethod.Name == "GetType" && inv.Arguments.Length == 0 && inv.Instance != null)
                {
                    var recv = Strip(inv.Instance);
                    if (IsDelegateMember(recv, "Target")) list.Add((null, true, true)); else list.Add((recv?.Type, false, true));
                }
                else if (inv.TargetMethod.Name == "GetTypeInfo" || inv.TargetMethod.Name == "AsType") list.AddRange(ReflTargets(inv.Instance ?? inv.Arguments.FirstOrDefault()?.Value, depth + 1));
            }
            else if (e is IPropertyReferenceOperation pr && (pr.Property.Name == "DeclaringType" || pr.Property.Name == "ReflectedType") && IsDelegateMember(Strip(pr.Instance), "Method"))
                list.Add((null, true, false));
            else if (e is IConditionalOperation co && co.WhenFalse != null) { list.AddRange(ReflTargets(co.WhenTrue, depth + 1)); list.AddRange(ReflTargets(co.WhenFalse, depth + 1)); }
            else if (e is ICoalesceOperation cc) { list.AddRange(ReflTargets(cc.Value, depth + 1)); list.AddRange(ReflTargets(cc.WhenNull, depth + 1)); }
            // a parameter of a method of the parts: the values its call sites pass (one level per step)
            else if (e is IParameterReferenceOperation pref && pref.Parameter.ContainingSymbol is IMethodSymbol pm && pm.MethodKind == MethodKind.Ordinary &&
                     pref.Parameter.RefKind == RefKind.None && !pref.Parameter.IsParams)
            {
                if (calls.TryGetValue(pm.OriginalDefinition, out var sites))
                    foreach (var cs in sites)
                    {
                        var arg = cs.Arguments.FirstOrDefault(a => a.Parameter != null && a.Parameter.Ordinal == pref.Parameter.Ordinal);
                        if (arg?.Value != null) list.AddRange(ReflTargets(arg.Value, depth + 1));
                    }
            }
            else
            {
                var init = SingleValue(e);
                if (init != null) list.AddRange(ReflTargets(init, depth + 1));
            }
            return list;
        }
        /// <summary>The one value a local (one initializer, no other write) or a static readonly field (its initializer)
        /// holds; null otherwise.</summary>
        IOperation SingleValue(IOperation e)
        {
            if (e is ILocalReferenceOperation l && l.Local.RefKind == RefKind.None && l.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax vd &&
                vd.Initializer != null && LocalWrite(l.Local, vd).At == null)
                return Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value);
            if (e is IFieldReferenceOperation f && f.Field.IsStatic && f.Field.IsReadOnly && f.Field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax fd && fd.Initializer != null)
                return Model(fd.SyntaxTree).GetOperation(fd.Initializer.Value);
            return null;
        }
        static bool IsDelegateMember(IOperation e, string name) =>
            e is IPropertyReferenceOperation p && p.Property.Name == name && p.Instance?.Type is INamedTypeSymbol dt && (dt.TypeKind == TypeKind.Delegate || DerivesFrom(dt, "System.Delegate"));
        bool IsPartType(ITypeSymbol t) => t != null && !(t is ITypeParameterSymbol) && t.OriginalDefinition.DeclaringSyntaxReferences.Any(r => partOf.ContainsKey(r.SyntaxTree));
        /// <summary>Why a reflected type is sensitive (null = not): a closure, an array, System.String, System.Object (typeof
        /// only), an install-capable type, a type declared in parts/, a compiler-made type.</summary>
        string SensitiveReflType(ITypeSymbol t, bool closure, bool fromGetType)
        {
            if (closure) return "a compiler-made closure type (a delegate's Target or Method)";
            if (t == null) return null;
            if (t is IArrayTypeSymbol || TypeKey(t) == "System.Array") return "an array type";
            if (t.SpecialType == SpecialType.System_String) return "System.String";
            if (t.SpecialType == SpecialType.System_Object && !fromGetType) return "System.Object";
            if (IsInstallType(t)) return "the install-capable type " + TypeKey(t);
            if (IsPartType(t)) return "the part type " + TypeKey(t);
            if (t.IsImplicitlyDeclared || !t.CanBeReferencedByName) return "a compiler-made type";
            return null;
        }
        /// <summary>Why the target object of a reflective write is sensitive: a string (a constant included), an array, a
        /// delegate's Target (a closure), a part or install-capable object.</summary>
        string SensitiveObject(IOperation e)
        {
            e = Strip(e);
            if (e == null) return null;
            if (e.ConstantValue.HasValue && e.ConstantValue.Value is string) return "a string constant (interned: every part shares it)";
            if (IsDelegateMember(e, "Target")) return "a closure (a delegate's Target)";
            var t = e.Type;
            if (t == null || t.SpecialType == SpecialType.System_Object) return null;
            return SensitiveReflType(t, false, true);
        }
        /// <summary>Why an Assembly is sensitive for enumeration: this assembly (a type declared in source:
        /// typeof(X).Assembly, x.GetType().Assembly, GetExecutingAssembly/GetCallingAssembly, Assembly.GetAssembly) or the
        /// assembly of an install-capable type; through single-value locals and static readonly fields.</summary>
        string SensitiveAssembly(IOperation e, int depth)
        {
            e = Strip(e);
            if (e == null || depth > 5) return null;
            if (e is IPropertyReferenceOperation pr && pr.Property.Name == "Assembly" && pr.Instance != null)
            {
                foreach (var (t, closure, _) in ReflTargets(pr.Instance, depth + 1))
                {
                    if (closure) return "a closure's assembly";
                    if (t != null && (IsInstallType(t) || InSource(t))) return "the assembly of " + TypeKey(t);
                }
                return SensitiveModule(pr.Instance, depth + 1);
            }
            if (e is IInvocationOperation inv && inv.TargetMethod.ContainingType != null && TypeKey(inv.TargetMethod.ContainingType.OriginalDefinition) == "System.Reflection.Assembly")
            {
                if (inv.TargetMethod.Name == "GetExecutingAssembly" || inv.TargetMethod.Name == "GetCallingAssembly") return "this assembly";
                if (inv.TargetMethod.Name == "GetAssembly")
                    foreach (var (t, closure, _) in ReflTargets(inv.Arguments.FirstOrDefault()?.Value, depth + 1))
                        if (closure || (t != null && (IsInstallType(t) || InSource(t)))) return "the assembly of " + (t == null ? "a closure" : TypeKey(t));
            }
            var init = SingleValue(e);
            return init == null ? null : SensitiveAssembly(init, depth + 1);
        }
        string SensitiveModule(IOperation e, int depth)
        {
            e = Strip(e);
            if (e == null || depth > 5) return null;
            if (e is IPropertyReferenceOperation pr && pr.Instance != null)
            {
                if (pr.Property.Name == "ManifestModule") return SensitiveAssembly(pr.Instance, depth + 1);
                if (pr.Property.Name == "Module")
                    foreach (var (t, closure, _) in ReflTargets(pr.Instance, depth + 1))
                        if (closure || (t != null && (IsInstallType(t) || InSource(t)))) return "the module of " + (t == null ? "a closure" : TypeKey(t));
            }
            var init = SingleValue(e);
            return init == null ? null : SensitiveModule(init, depth + 1);
        }

        /// <summary>harmony-dispose (review round 6, findings E16/E17 and e-dispose-generic/-foreach/-array-covariance/-box;
        /// fail closed): where a Harmony value may stand. Null = allowed: an argument of a Harmony-typed parameter (HookHub,
        /// a part helper), a store or initializer of a Harmony variable, a return of a Harmony, a reference comparison,
        /// `is null` / `is not null`, the receiver of a Harmony member, a branch of ?: / ?? whose result is a Harmony.
        /// Anything else (a conversion to object, an interface, a type parameter or dynamic; a lock; an interpolation; ...)
        /// is the reason text.</summary>
        static string HarmonyValueUse(IOperation op, int depth)
        {
            if (depth > 8) return "used too deep to follow";
            var e = op;
            while (e.Parent is IParenthesizedOperation) e = e.Parent;
            var p = e.Parent;
            switch (p)
            {
                case null: case IExpressionStatementOperation _: return null;
                case IArgumentOperation a: return a.Parameter != null && IsHarmony(a.Parameter.Type) ? null : "passed to a parameter of another type";
                case ISimpleAssignmentOperation _: case ICoalesceAssignmentOperation _: case IVariableInitializerOperation _: case IFieldInitializerOperation _:
                case IPropertyInitializerOperation _: case IReturnOperation _: case IBinaryOperation _: return null;
                case IConversionOperation c:
                    if (IsHarmony(c.Type)) return HarmonyValueUse(c, depth + 1);
                    if (c.Parent is IBinaryOperation bo && (bo.OperatorKind == BinaryOperatorKind.Equals || bo.OperatorKind == BinaryOperatorKind.NotEquals)) return null;
                    return "converted to " + TypeKey(c.Type);
                case IIsPatternOperation ip:
                    return ip.Pattern.DescendantsAndSelf().OfType<IPatternOperation>().All(pt => pt is IConstantPatternOperation || pt is INegatedPatternOperation || (pt.NarrowedType != null && IsHarmony(pt.NarrowedType)))
                        ? null : "matched against another type";
                case IIsTypeOperation it: return IsHarmony(it.TypeOperand) ? null : "tested against another type";
                case IConditionalOperation co when co.Condition != e: return IsHarmony(co.Type) ? HarmonyValueUse(co, depth + 1) : "a branch of a conditional of another type";
                case ICoalesceOperation cc: return IsHarmony(cc.Type) ? HarmonyValueUse(cc, depth + 1) : "a side of ?? of another type";
                case IConditionalAccessOperation ca when ca.Operation == e: return null;
                case IPropertyReferenceOperation pr when pr.Instance == e: return pr.Property.ContainingType != null && IsHarmony(pr.Property.ContainingType) ? null : "the receiver of " + pr.Property.Name;
                case IFieldReferenceOperation fr when fr.Instance == e: return fr.Field.ContainingType != null && IsHarmony(fr.Field.ContainingType) ? null : "the receiver of " + fr.Field.Name;
                case IInvocationOperation iv when iv.Instance == e: return iv.TargetMethod.ContainingType != null && IsHarmony(iv.TargetMethod.ContainingType) ? null : "the receiver of " + iv.TargetMethod.Name;
            }
            return "used as " + p.Kind;
        }
        /// <summary>A type built from Harmony: an array or pointer of it, or a generic type with it as a type argument (at any
        /// depth).</summary>
        static bool BuiltFromHarmony(ITypeSymbol t, int depth)
        {
            if (t == null || depth > 8) return false;
            if (t is IArrayTypeSymbol a) return IsHarmony(a.ElementType) || BuiltFromHarmony(a.ElementType, depth + 1);
            if (t is IPointerTypeSymbol pt) return IsHarmony(pt.PointedAtType) || BuiltFromHarmony(pt.PointedAtType, depth + 1);
            if (t is INamedTypeSymbol n) return n.TypeArguments.Any(x => IsHarmony(x) || BuiltFromHarmony(x, depth + 1)) || (n.ContainingType != null && BuiltFromHarmony(n.ContainingType, depth + 1));
            return false;
        }

        /// <summary>reflect-install-type (review round 6, finding e-reflect-type-local-box; fail closed): typeof(X) of an
        /// install-capable X, and x.GetType() of an install-capable x, may only be a HookHub argument (or a D-M1-23 helper
        /// argument that feeds HookHub designators only), a type comparison operand, the receiver of a reflection lookup
        /// (whose result reflect-install-type, reflect-name and reflect-field check), or read for its Name, FullName or
        /// Namespace. Stored, passed elsewhere, put in an array or a conditional, or read for its Assembly, Module or
        /// members, it is a hit (the round-5 rule saw only a typeof written at the lookup). Runs after the installs are
        /// evaluated (ParameterFeedsHookHubOnly).</summary>
        void CheckInstallTypeofs()
        {
            foreach (var ps in input.Parts)
            {
                cur = ps;
                var model = Model(ps.Tree);
                foreach (var node in ps.Tree.GetRoot().DescendantNodes())
                {
                    IOperation op = null; ITypeSymbol t = null;
                    if (node is TypeOfExpressionSyntax && model.GetOperation(node) is ITypeOfOperation to) { op = to; t = to.TypeOperand; }
                    else if (node is InvocationExpressionSyntax && model.GetOperation(node) is IInvocationOperation gi && gi.TargetMethod.Name == "GetType" && gi.Arguments.Length == 0 && gi.Instance != null)
                    { op = gi; t = Strip(gi.Instance)?.Type; }
                    if (op == null || t == null || !IsInstallType(t)) continue;
                    if (node.Ancestors().OfType<AttributeSyntax>().Any()) { Deny(node, "reflect-install-type", "'" + Short(node) + "' in an attribute (an install-capable Type)"); continue; }
                    var bad = ValueUse(op, "type", 0);
                    if (bad != null) Deny(node, "reflect-install-type", "'" + Short(node) + "' " + bad + " (an install-capable Type may only be a HookHub argument, a type comparison operand, the receiver of a reflection lookup, read for its Name/FullName/Namespace, or its Assembly for Location/FullName/GetName; through a local with one initializer or a parameter of a part method)");
                }
            }
        }
        /// <summary>Review round 6: where an install-capable Type ("type") or its Assembly ("assembly") flows: through a local
        /// with one initializer (every use of the local) and a parameter of a method of the part (every use of the
        /// parameter), to the allowed sinks; null = every path ends in one, otherwise the reason. Assembly sinks: Location,
        /// FullName, GetName() and comparisons (the SRC pin checks `Hash(typeof(Harmony).Assembly.Location)`, PinFile).</summary>
        string ValueUse(IOperation op, string kind, int depth)
        {
            if (depth > 4) return "flows too far to follow";
            var e = op;
            while (e.Parent is IConversionOperation || e.Parent is IParenthesizedOperation) e = e.Parent;
            var p = e.Parent;
            if (p is IVariableInitializerOperation vi && vi.Parent is IVariableDeclaratorOperation vd && vd.Symbol.RefKind == RefKind.None && vd.Syntax is VariableDeclaratorSyntax decl)
            {
                if (LocalWrite(vd.Symbol, decl).At != null) return "is stored in local '" + vd.Symbol.Name + "', which is written again";
                var body = BodyOperation(decl);
                if (body == null) return "is stored in local '" + vd.Symbol.Name + "'";
                foreach (var r in body.Descendants().OfType<ILocalReferenceOperation>().Where(r => SymbolEqualityComparer.Default.Equals(r.Local, vd.Symbol)))
                { var w = ValueUse(r, kind, depth + 1); if (w != null) return w; }
                return null;
            }
            if (p is IArgumentOperation a && a.Parameter != null && a.Parent is IInvocationOperation ai && !IsHookHub(ai.TargetMethod) && ai.TargetMethod.MethodKind == MethodKind.Ordinary &&
                InPart(ai.TargetMethod.ContainingType, cur))
            {
                var pm = ai.TargetMethod.OriginalDefinition; var par = pm.Parameters[a.Parameter.Ordinal];
                if (par.RefKind != RefKind.None || par.IsParams || a.ArgumentKind != ArgumentKind.Explicit) return "is passed to " + Describe(pm) + " by reference or as a params element";
                var decl2 = pm.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<BaseMethodDeclarationSyntax>().FirstOrDefault(x => x.Body != null || x.ExpressionBody != null);
                var body = decl2 == null ? null : Model(decl2.SyntaxTree).GetOperation(decl2);
                if (body == null) return "is passed to " + Describe(pm) + ", whose body cannot be read";
                foreach (var d in body.Descendants())
                    if (WriteOf(d, x => x is IParameterReferenceOperation pr0 && SymbolEqualityComparer.Default.Equals(pr0.Parameter.OriginalDefinition, par)) != null) return "is passed to " + Describe(pm) + ", which writes its parameter '" + par.Name + "'";
                foreach (var r in body.Descendants().OfType<IParameterReferenceOperation>().Where(r => SymbolEqualityComparer.Default.Equals(r.Parameter.OriginalDefinition, par)))
                { var w = ValueUse(r, kind, depth + 1); if (w != null) return w + " (in " + Describe(pm) + ")"; }
                return null;
            }
            if (p is IBinaryOperation bo && (bo.OperatorKind == BinaryOperatorKind.Equals || bo.OperatorKind == BinaryOperatorKind.NotEquals)) return null;
            // an element (or tuple element) of the initializer of a static readonly table field that a reviewed
            // install-type-table row of build/partspass-rules.tsv names (SRC CoopTransitionGatePins.Symbolic: the ready-line
            // symbolic table stays, migration design:150-152); the row is the review of that table's uses
            if (kind == "type")
            {
                var up = e;
                while (up.Parent is ITupleOperation || up.Parent is IConversionOperation || up.Parent is IArrayInitializerOperation || up.Parent is IArrayCreationOperation) up = up.Parent;
                if (up != e && up.Parent is IFieldInitializerOperation fi && fi.InitializedFields.Length == 1 && fi.InitializedFields[0].IsStatic && fi.InitializedFields[0].IsReadOnly &&
                    ruleSets["install-type-table"].Contains(TypeKey(fi.InitializedFields[0].ContainingType.OriginalDefinition) + "::" + fi.InitializedFields[0].Name)) return null;
            }
            if (kind == "assembly")
            {
                if (p is IPropertyReferenceOperation apr && apr.Instance == e && (apr.Property.Name == "Location" || apr.Property.Name == "FullName")) return null;
                if (p is IInvocationOperation aiv && aiv.Instance == e && aiv.TargetMethod.Name == "GetName" && aiv.Arguments.Length == 0) return null;
                return "(its Assembly) " + (p == null ? "is used" : p is IPropertyReferenceOperation ap2 && ap2.Instance == e ? "is read for its " + ap2.Property.Name : p is IInvocationOperation ai2 && ai2.Instance == e ? "is the receiver of " + ai2.TargetMethod.Name : "is used as " + p.Kind);
            }
            switch (p)
            {
                case IArgumentOperation a2 when a2.Parent is IInvocationOperation ai3:
                    {
                        var am = ai3.TargetMethod;
                        var ao = am.ContainingType == null ? "" : TypeKey(am.ContainingType.OriginalDefinition);
                        if (IsHookHub(am)) return null;
                        if (ReflectOwners.Contains(ao) && (ReflectNames.Contains(am.Name) || FieldLookupNames.Contains(am.Name))) return null;
                        if (ao == "System.Type" && TypeCompareNames.Contains(am.Name)) return null;
                        return "is passed to " + Describe(am);
                    }
                case IInvocationOperation iv when iv.Instance == e:
                    {
                        var io = iv.TargetMethod.ContainingType == null ? "" : TypeKey(iv.TargetMethod.ContainingType.OriginalDefinition);
                        if (ReflectOwners.Contains(io) && (ReflectNames.Contains(iv.TargetMethod.Name) || FieldLookupNames.Contains(iv.TargetMethod.Name) || TypeNavigation.Contains(iv.TargetMethod.Name))) return null;
                        if (TypeCompareNames.Contains(iv.TargetMethod.Name)) return null;
                        return "is the receiver of " + iv.TargetMethod.Name;
                    }
                case IPropertyReferenceOperation pr when pr.Instance == e:
                    if (pr.Property.Name == "Assembly") return ValueUse(pr, "assembly", depth + 1);
                    return TypeNameReads.Contains(pr.Property.Name) ? null : "is read for its " + pr.Property.Name;
            }
            return "is " + (p == null ? "used" : "used as " + p.Kind);
        }
        /// <summary>System.Type members that return other types (metadata): GetNestedType (SRC CoopComboFix/ComboFixPatch.cs:154
        /// reads the orig_ delegate type of a Hook_* class), GetInterface(s), GetGenericArguments, GetElementType.</summary>
        static readonly string[] TypeNavigation = { "GetNestedType", "GetNestedTypes", "GetInterface", "GetInterfaces", "GetGenericArguments", "GetElementType", "GetGenericTypeDefinition" };

        /// <summary>Whether symbol s is the type typeKey, a type nested in it, or a member of one of them.</summary>
        static bool InTypeChain(ISymbol s, string typeKey)
        {
            // a type, or a member (method, field, property, event); not a parameter name of a named argument (`prefix:`)
            if (!(s is INamedTypeSymbol || s is IMethodSymbol || s is IFieldSymbol || s is IPropertySymbol || s is IEventSymbol)) return false;
            for (var t = s as INamedTypeSymbol ?? s?.ContainingType; t != null; t = t.ContainingType)
                if (TypeKey(t.OriginalDefinition) == typeKey) return true;
            return false;
        }

        /// <summary>Review round 4 (finding "HookHub property accessors, fields and nested-type members are accepted without a
        /// hookhub-api.tsv row"; migration design 10.3 item 26): every symbol of HookHub's type chain that a part names is a
        /// reviewed member: the HookHub type itself, or one of its methods (each checked against build/hookhub-api.tsv by
        /// Classify and RejectIndirectReferences). A field, property or event of HookHub, a type nested in it and every
        /// member of such a type fail the build.</summary>
        void CheckHookHubMember(ISymbol s, SyntaxNode at)
        {
            if (s == null || !InTypeChain(s, PartsPass.HookHubType)) return;
            if (s is INamedTypeSymbol t && TypeKey(t.OriginalDefinition) == PartsPass.HookHubType) return;
            if (s is IMethodSymbol m && m.ContainingType != null && TypeKey(m.ContainingType.OriginalDefinition) == PartsPass.HookHubType && m.MethodKind == MethodKind.Ordinary) return;
            Error(at, "HookHub member " + Describe(s) + (s is ITypeSymbol ? " (a nested type)" : "") + " is not in build/hookhub-api.tsv: parts use only the reviewed HookHub methods (" + string.Join(", ", hubRole.Keys.OrderBy(x => x, StringComparer.Ordinal)) + ")");
        }

        void CheckGuardedSymbol(ISymbol s, SyntaxNode at, int depth)
        {
            if (s == null || depth > 8) return;
            switch (s)
            {
                case ITypeSymbol t: CheckGuardedType(t, at, null, depth); break;
                case IMethodSymbol m:
                    {
                        var d = (m.ReducedFrom ?? m).OriginalDefinition;
                        CheckGuardedType(d.ContainingType, at, d, depth);
                        foreach (var ta in m.TypeArguments) CheckGuardedType(ta, at, null, depth + 1);
                        break;
                    }
                case IFieldSymbol _: case IPropertySymbol _: case IEventSymbol _:
                    CheckGuardedType(s.ContainingType, at, s.OriginalDefinition, depth); break;
            }
        }

        void CheckGuardedType(ITypeSymbol t, SyntaxNode at, ISymbol member, int depth)
        {
            if (t == null || depth > 8) return;
            if (t is IArrayTypeSymbol a) { CheckGuardedType(a.ElementType, at, null, depth + 1); return; }
            if (t is IPointerTypeSymbol p) { CheckGuardedType(p.PointedAtType, at, null, depth + 1); return; }
            if (!(t is INamedTypeSymbol n)) return;
            foreach (var ta in n.TypeArguments) CheckGuardedType(ta, at, null, depth + 1);
            var def = n.OriginalDefinition;
            var outer = def; while (outer.ContainingType != null) outer = outer.ContainingType;
            var ns = outer.ContainingNamespace == null || outer.ContainingNamespace.IsGlobalNamespace ? "" : outer.ContainingNamespace.ToDisplayString();
            string why = ruleSets["guarded-namespace"].FirstOrDefault(g => ns == g || ns.StartsWith(g + ".", StringComparison.Ordinal));
            if (why != null) why = "namespace " + why;
            else if (def.ContainingAssembly != null && ruleSets["guarded-assembly"].Contains(def.ContainingAssembly.Name)) why = "assembly " + def.ContainingAssembly.Name;
            // review round 4 (finding "native hook install routes outside HarmonyLib, MonoMod and Hook_*"): a restricted-type
            // row guards one type of an otherwise open library (ModCore.Modules.HashlinkHooks/NativeHooks,
            // HaxeProxy.Runtime.Internals.HaxeProxyHelper) and the types nested in it
            if (why == null)
                for (var x = def; x != null && why == null; x = x.ContainingType)
                    if (ruleSets["restricted-type"].Contains(TypeKey(x))) why = "restricted type " + TypeKey(x);
            if (why == null) return;
            var key = TypeKey(def);
            if (!ruleSets["guarded-type"].Contains(key)) { Error(at, key + " in parts/ is a guarded type (" + why + ") that build/partspass-rules.tsv does not list; parts install through HookHub only"); return; }
            if (member == null || !memberRestricted.Contains(key)) return;
            var name = member is IMethodSymbol mm && (mm.MethodKind == MethodKind.Constructor || mm.MethodKind == MethodKind.StaticConstructor) ? ".ctor"
                     : member is IMethodSymbol acc && acc.AssociatedSymbol != null ? acc.AssociatedSymbol.Name : member.Name;
            if (!ruleSets["guarded-member"].Contains(key + "::" + name))
                Error(at, (key.StartsWith("HarmonyLib.", StringComparison.Ordinal) ? "direct Harmony call " : "guarded member ") + key + "." + name +
                          " in parts/ (not a guarded-member row of build/partspass-rules.tsv); install through HookHub.Patch, HookHub.AddEvent or HookHub.Unpatch");
        }

        /// <summary>Review finding "indirect installs escape extraction": a HookHub method or EventInfo.AddEventHandler/
        /// RemoveEventHandler referenced other than by a direct call (a method group, a delegate creation, a function
        /// pointer) bypasses Classify and the extraction. nameof(...) stays allowed. (A Harmony member a part may not call
        /// fails in CheckGuardedSymbols however it is referenced.)</summary>
        void RejectIndirectReferences(PartSource ps, SemanticModel model)
        {
            foreach (var id in ps.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                var text = id.Identifier.ValueText;
                if (!IndirectNames.Contains(text)) continue;
                var info = model.GetSymbolInfo(id);
                var syms = info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray();
                var m = syms.OfType<IMethodSymbol>().FirstOrDefault(s => IsHookHub(s) ||
                    ((s.Name == "AddEventHandler" || s.Name == "RemoveEventHandler") && DerivesFrom(s.ContainingType, "System.Reflection.EventInfo")));
                if (m == null) continue;
                ExpressionSyntax e = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id ? ma : id.Parent is MemberBindingExpressionSyntax mb && mb.Name == id ? (ExpressionSyntax)mb : id;
                if (e.Parent is InvocationExpressionSyntax ie && ie.Expression == e) continue;
                if (id.Ancestors().OfType<InvocationExpressionSyntax>().Any(x => x.Expression is IdentifierNameSyntax n && n.Identifier.ValueText == "nameof" && model.GetOperation(x) is INameOfOperation)) continue;
                Error(id, (IsHookHub(m) ? "HookHub." : TypeKey(m.ContainingType.OriginalDefinition) + ".") + m.Name + " used as a method group or delegate in parts/; call it directly so the build can extract and count it");
            }
        }

        /// <summary>Simple names worth a symbol lookup in RejectIndirectReferences: the methods of HookHub in this
        /// compilation, and the two EventInfo methods.</summary>
        HashSet<string> IndirectNames
        {
            get
            {
                if (indirectNames != null) return indirectNames;
                indirectNames = new HashSet<string>(StringComparer.Ordinal) { "AddEventHandler", "RemoveEventHandler" };
                foreach (var m in comp.GetTypeByMetadataName(PartsPass.HookHubType)?.GetMembers().OfType<IMethodSymbol>() ?? Enumerable.Empty<IMethodSymbol>())
                    indirectNames.Add(m.Name);
                return indirectNames;
            }
        }
        HashSet<string> indirectNames;

        static bool DerivesFrom(INamedTypeSymbol t, string key)
        {
            for (var x = t; x != null; x = x.BaseType) if (TypeKey(x.OriginalDefinition) == key) return true;
            return false;
        }

        // ---------------------------------------------------------------- values and evaluation (D-M1-23)
        abstract class Val { }
        sealed class ConstV : Val { public readonly object Value; public ConstV(object v) { Value = v; } }
        // M1 B5b (gap G-B5-1): ByRef = the by-reference type T& of `typeof(T).MakeByRefType()` (an out/ref parameter type)
        sealed class TypeV : Val { public readonly ITypeSymbol Type; public readonly bool ByRef; public TypeV(ITypeSymbol t, bool byRef = false) { Type = t; ByRef = byRef; } }
        sealed class ArrayV : Val { public readonly List<Val> Items; public ArrayV(List<Val> i) { Items = i; } }
        sealed class TargetV : Val { public string Key, Form; public IMethodSymbol Method; }
        sealed class EventV : Val { public string Key; }
        sealed class PatchV : Val { public string Kind, MethodKey, Priority, Before, After; public IMethodSymbol Method; }

        sealed class Env
        {
            public IMethodSymbol Helper;
            public IInvocationOperation CallSite;
            public bool AllowHelper;
            public List<KeyValuePair<ILocalSymbol, Val>> Bound = new List<KeyValuePair<ILocalSymbol, Val>>();
            Env Copy() => new Env { Helper = Helper, CallSite = CallSite, AllowHelper = AllowHelper, Bound = Bound };
            public Env Bind(ILocalSymbol l, Val v) { var e = Copy(); e.Bound = new List<KeyValuePair<ILocalSymbol, Val>>(Bound) { new KeyValuePair<ILocalSymbol, Val>(l, v) }; return e; }
            public Env WithHelper(IMethodSymbol h, IInvocationOperation cs) { var e = Copy(); e.Helper = h; e.CallSite = cs; e.AllowHelper = false; return e; }
            public Env Caller() { var e = Copy(); e.Helper = null; e.CallSite = null; e.AllowHelper = false; return e; }
            public bool TryGet(ILocalSymbol l, out Val v)
            {
                foreach (var kv in Bound) if (SymbolEqualityComparer.Default.Equals(kv.Key, l)) { v = kv.Value; return true; }
                v = null; return false;
            }
        }

        sealed class EvalError : Exception { public readonly SyntaxNode At; public EvalError(SyntaxNode at, string m) : base(m) { At = at; } }
        sealed class NeedForeach : Exception { public readonly ILocalSymbol Local; public readonly List<Val> Items; public NeedForeach(ILocalSymbol l, List<Val> i) { Local = l; Items = i; } }
        sealed class NeedHelper : Exception { public readonly IParameterSymbol Parameter; public readonly SyntaxNode At; public NeedHelper(IParameterSymbol p, SyntaxNode at) { Parameter = p; At = at; } }

        static bool IsNull(Val v) => v == null || (v is ConstV c && c.Value == null);

        /// <summary>M1 B5b (gap G-B5-1): System.Type.MakeByRefType() with no argument, on an instance.</summary>
        static bool IsMakeByRef(IInvocationOperation inv) => inv.TargetMethod.Name == "MakeByRefType" && inv.Arguments.Length == 0 && inv.Instance != null &&
                                                             TypeKey(inv.TargetMethod.ContainingType) == "System.Type";

        Val Eval(IOperation op, Env env, bool fields)
        {
            if (op == null) return new ConstV(null);
            if (op.ConstantValue.HasValue) return new ConstV(op.ConstantValue.Value);
            switch (op)
            {
                case IConversionOperation c:
                    if (c.Conversion.IsUserDefined) throw new EvalError(op.Syntax, "user-defined conversion (" + Describe(c.Conversion.MethodSymbol) + ") in a HookHub argument; its value is computed at run time");
                    return Eval(c.Operand, env, fields);
                case IParenthesizedOperation pa: return Eval(pa.Operand, env, fields);
                case ITypeOfOperation t: return new TypeV(t.TypeOperand);
                case IDefaultValueOperation dv:
                    if (dv.Type != null && dv.Type.IsValueType && dv.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
                        throw new EvalError(op.Syntax, "default of the value type " + TypeKey(dv.Type) + " in a HookHub argument is not null");
                    return new ConstV(null);
                // review round 4 (finding "D-M1-23 extraction is still unsound for mutable values"): D-M1-23 (c) arrays hold (a)
                // values only: a one-dimensional array of an immutable element type (string, System.Type, an enum, a
                // primitive) whose elements are constants or typeofs. A jagged array, an array of HarmonyMethod (designator
                // results) or of any other mutable type can be changed through an element without a write of the array.
                case IArrayCreationOperation a:
                    if (a.Initializer == null) throw new EvalError(op.Syntax, "array without an initializer");
                    CheckImmutableArray(a.Type, op.Syntax);
                    return ImmutableItems(a.Initializer.ElementValues.Select(e => Eval(e, env, fields)).ToList(), op.Syntax);
                case IArrayInitializerOperation ai:
                    return ImmutableItems(ai.ElementValues.Select(e => Eval(e, env, fields)).ToList(), op.Syntax);
                case ICollectionExpressionOperation ce:
                    if (ce.Elements.Any(e => e is ISpreadOperation)) throw new EvalError(op.Syntax, "spread in a collection expression");
                    CheckImmutableArray(ce.Type, op.Syntax);
                    return ImmutableItems(ce.Elements.Select(e => Eval(e, env, fields)).ToList(), op.Syntax);
                case IParameterReferenceOperation p: return EvalParameter(p, env, fields);
                case ILocalReferenceOperation l: return EvalLocal(l, env, fields);
                case IFieldReferenceOperation f:
                    // M1 B5a (false reject of the SRC pattern `static EventInfo Hook; ... Hook=<lookup>; Hook.AddEventHandler(null, h)`,
                    // part 14): a static field of a member type of the part, written once with a target or event designator
                    if (!fields && f.Field.IsStatic && ImmutableMemberType(f.Field.Type)) return EvalMemberField(f);
                    if (!fields) throw new EvalError(op.Syntax, "run-time argument: field " + f.Field.Name + " (write typeof/nameof/a constant at the call; only foreach may read a static readonly array)");
                    return EvalField(f);
                case IInvocationOperation inv when IsDesignator(inv.TargetMethod):
                    return EvalDesignator(inv, env);
                // M1 B5b (gap G-B5-1, round-8 finding R8-2: the correct conversions of SRC DownedAnchorPatch.cs:83-86 and
                // InventorySlotPatch.cs:73-74 failed): `typeof(T).MakeByRefType()` (inline, or through a local with one
                // initializer) is the by-reference argument type T& of an out/ref parameter; its receiver must itself be a
                // typeof value that is not by-reference (HookHub.TypesMatch compares ParameterType, which is T& there)
                case IInvocationOperation mr when IsMakeByRef(mr):
                    {
                        var inner = Eval(mr.Instance, env, fields);
                        if (inner is TypeV tv && !tv.ByRef) return new TypeV(tv.Type, true);
                        throw new EvalError(op.Syntax, "MakeByRefType() of '" + Short(mr.Instance.Syntax) + "': only typeof(T).MakeByRefType() names a by-reference argument type");
                    }
                case ICoalesceOperation co:
                    {
                        var v = Eval(co.Value, env, fields);
                        // review round 3: a designator throws instead of returning null (platform contract), so `??` on its
                        // result would never take the right side at run time while the extraction might
                        if (IsDesignatorValue(v)) throw new EvalError(co.Syntax, "`??` on a HookHub designator result: designators throw instead of returning null, so its right side is never used");
                        return IsNull(v) ? Eval(co.WhenNull, env, fields) : v;
                    }
                case IConditionalOperation cond when cond.WhenFalse != null:
                    return EvalBool(cond.Condition, env) ? Eval(cond.WhenTrue, env, fields) : Eval(cond.WhenFalse, env, fields);
            }
            throw new EvalError(op.Syntax, "run-time argument (" + op.Kind + " '" + Short(op.Syntax) + "'); D-M1-23 allows constants, typeof, nameof, one-level helper parameters and array elements iterated by foreach");
        }

        /// <summary>Review round 4: an array value of D-M1-23 has a one-dimensional array type with an immutable element type.</summary>
        static void CheckImmutableArray(ITypeSymbol t, SyntaxNode at)
        {
            if (!(t is IArrayTypeSymbol at2) || at2.Rank != 1 || !ImmutableType(at2.ElementType))
                throw new EvalError(at, "array of type " + TypeKey(t) + " in a HookHub argument: D-M1-23 (c) takes one-dimensional arrays of (a) values only (string, System.Type, enums, primitives), whose elements cannot change without a write of the array");
        }
        /// <summary>The elements of an array value: constants (null included) and typeofs only, the (a) values of D-M1-23.</summary>
        static ArrayV ImmutableItems(List<Val> items, SyntaxNode at)
        {
            if (items.Any(v => !(v is ConstV) && !(v is TypeV)))
                throw new EvalError(at, "an array element of a HookHub argument is not a constant, typeof or nameof (D-M1-23 c: arrays of (a) values only; no nested array, no designator result)");
            return new ArrayV(items);
        }
        /// <summary>string, System.Type, enums and primitives (and nullable ones): values that cannot change in place.</summary>
        static bool ImmutableType(ITypeSymbol t)
        {
            if (t is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) t = nt.TypeArguments[0];
            if (t == null) return false;
            if (t.SpecialType == SpecialType.System_String || TypeKey(t) == "System.Type" || t.TypeKind == TypeKind.Enum) return true;
            switch (t.SpecialType)
            {
                case SpecialType.System_Boolean: case SpecialType.System_Char: case SpecialType.System_SByte: case SpecialType.System_Byte:
                case SpecialType.System_Int16: case SpecialType.System_UInt16: case SpecialType.System_Int32: case SpecialType.System_UInt32:
                case SpecialType.System_Int64: case SpecialType.System_UInt64: case SpecialType.System_Single: case SpecialType.System_Double:
                case SpecialType.System_Decimal: return true;
            }
            return false;
        }

        bool EvalBool(IOperation op, Env env)
        {
            if (op.ConstantValue.HasValue && op.ConstantValue.Value is bool b) return b;
            switch (op)
            {
                case IConversionOperation c when c.Conversion.IsUserDefined:
                    throw new EvalError(op.Syntax, "user-defined conversion to bool in a HookHub argument condition");
                case IConversionOperation c: return EvalBool(c.Operand, env);
                case IUnaryOperation u when u.OperatorKind == UnaryOperatorKind.Not: return !EvalBool(u.Operand, env);
                case IBinaryOperation bo when bo.OperatorKind == BinaryOperatorKind.ConditionalAnd: return EvalBool(bo.LeftOperand, env) && EvalBool(bo.RightOperand, env);
                case IBinaryOperation bo when bo.OperatorKind == BinaryOperatorKind.ConditionalOr: return EvalBool(bo.LeftOperand, env) || EvalBool(bo.RightOperand, env);
                case IBinaryOperation bo when bo.OperatorKind == BinaryOperatorKind.Equals || bo.OperatorKind == BinaryOperatorKind.NotEquals:
                    {
                        bool eq = Same(Eval(bo.LeftOperand, env, false), Eval(bo.RightOperand, env, false), op);
                        return bo.OperatorKind == BinaryOperatorKind.Equals ? eq : !eq;
                    }
                case IIsPatternOperation ip when ip.Pattern is IConstantPatternOperation cp:
                    return Same(Eval(ip.Value, env, false), Eval(cp.Value, env, false), op);
                case IIsPatternOperation ip when ip.Pattern is INegatedPatternOperation np && np.Pattern is IConstantPatternOperation ncp:
                    return !Same(Eval(ip.Value, env, false), Eval(ncp.Value, env, false), op);
            }
            throw new EvalError(op.Syntax, "run-time condition '" + Short(op.Syntax) + "' in a HookHub argument");
        }

        static bool IsDesignatorValue(Val v) => v is TargetV || v is PatchV || v is EventV;

        static bool Same(Val a, Val b, IOperation at)
        {
            if (IsDesignatorValue(a) || IsDesignatorValue(b))
                throw new EvalError(at.Syntax, "a comparison on a HookHub designator result: designators throw instead of returning null (platform contract), so the extraction cannot follow it");
            if (IsNull(a) || IsNull(b)) return IsNull(a) && IsNull(b);
            if (a is ConstV ca && b is ConstV cb) return Equals(ca.Value, cb.Value);
            if (a is TypeV ta && b is TypeV tb) return ta.ByRef == tb.ByRef && SymbolEqualityComparer.Default.Equals(ta.Type, tb.Type);
            throw new EvalError(at.Syntax, "cannot compare these HookHub argument values statically");
        }

        Val EvalParameter(IParameterReferenceOperation p, Env env, bool fields)
        {
            if (env.Helper != null && SymbolEqualityComparer.Default.Equals(p.Parameter.ContainingSymbol.OriginalDefinition, env.Helper))
            {
                CheckHelperParameter(env.Helper, p.Parameter);
                var arg = env.CallSite.Arguments.FirstOrDefault(a => a.Parameter != null && a.Parameter.Ordinal == p.Parameter.Ordinal);
                if (arg == null) throw new EvalError(env.CallSite.Syntax, "no argument for helper parameter '" + p.Parameter.Name + "'");
                // review round 2: the call-site argument this expansion consumed (PlanCounters accepts a nameof of a
                // multi-target patch method inside it when the parameter only feeds HookHub)
                if (arg.ArgumentKind == ArgumentKind.Explicit && arg.Value?.Syntax != null) helperArgs[arg.Value.Syntax] = p.Parameter.OriginalDefinition;
                return Eval(arg.Value, env.Caller(), fields);
            }
            if (env.Helper == null && env.AllowHelper) throw new NeedHelper(p.Parameter, p.Syntax);
            throw new EvalError(p.Syntax, "run-time argument: parameter '" + p.Parameter.Name + "' of " + Describe(p.Parameter.ContainingSymbol) +
                (env.AllowHelper ? "" : " (D-M1-23 expands one helper level only)"));
        }

        Val EvalLocal(ILocalReferenceOperation l, Env env, bool fields)
        {
            if (env.TryGet(l.Local, out var v)) return v;
            var decl = l.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
            if (decl is ForEachStatementSyntax fe)
            {
                var loop = Model(fe.SyntaxTree).GetOperation(fe) as IForEachLoopOperation;
                if (loop == null) throw new EvalError(l.Syntax, "foreach not bound");
                var coll = Eval(loop.Collection, env, true);
                if (!(coll is ArrayV av) || av.Items.Count == 0) throw new EvalError(fe.Expression, "foreach over '" + Short(fe.Expression) + "': only a non-empty static readonly array field of the part or an inline array of constants can feed a HookHub argument");
                // review round 5 (finding D12): a foreach variable is read-only, but an `in` argument (with or without the
                // keyword) or a `ref readonly` local aliases it
                var fw = LocalWrite(l.Local, fe);
                if (fw.At != null) throw new EvalError(fw.At, (fw.Kind == "byref" ? "deny-list byref-value: " : "") + "foreach variable '" + l.Local.Name + "' feeds a HookHub argument but is " +
                    (fw.Kind == "byref" ? "passed or aliased by reference (an in/ref readonly alias can be written through; build/deny-list.tsv, D-M1-30)" : "written"));
                throw new NeedForeach(l.Local, av.Items);
            }
            if (decl is VariableDeclaratorSyntax vd && vd.Initializer != null && l.Local.RefKind == RefKind.None)
            {
                var lw = LocalWrite(l.Local, vd);
                var w = lw.At;
                // M1 B5a (the first ported parts, false reject of the SRC pattern `MethodInfo target=null; ... target=<lookup>;
                // harmony.Patch(target, ...)`): a local of a member type (MethodBase/MethodInfo/ConstructorInfo/EventInfo)
                // whose writes are null except one plain assignment of a target or event designator result holds that one
                // value wherever it is not null (a null at the install makes HookHub throw, fail closed)
                if (w != null && lw.Kind == "write" && ImmutableMemberType(l.Local.Type))
                    return EvalNullOrOneDesignator(l.Local, vd, env);
                if (w != null) throw new EvalError(w, lw.Kind == "byref"
                    ? "deny-list byref-value: local '" + l.Local.Name + "' feeds a HookHub argument but is passed or aliased by reference (an in/ref readonly alias can be written through; build/deny-list.tsv, D-M1-30)"
                    : "local '" + l.Local.Name + "' feeds a HookHub argument but is assigned again");
                var lv = Eval(Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value), env, fields);
                // review round 3 (finding "D-M1-23 extraction is unsound for mutable values held in locals"): an array or a
                // designator result can change after the initializer without an assignment of the local itself
                var scope = vd.Ancestors().LastOrDefault(a => a is BaseMethodDeclarationSyntax || a is AccessorDeclarationSyntax || a is BasePropertyDeclarationSyntax) ?? vd.SyntaxTree.GetRoot();
                // M1 B5a: a target or event designator result (a MethodBase or EventInfo) cannot change in place, so only a
                // patch designator result (a HarmonyMethod: priority, before, after are fields) is checked for its uses
                var misuse = MutableUse(l.Local, scope, lv is ArrayV ? "array" : lv is PatchV ? "designator" : null);
                if (misuse != null) throw new EvalError(misuse, ByRefPrefix(misuse) + "local '" + l.Local.Name + "' holds " + (lv is ArrayV ? "an array that is written or passed on (only foreach, element reads, .Length and a direct HookHub argument)" : "a HookHub designator result that is used other than as a direct HookHub argument") + "; the extracted value would not be the installed one");
                return lv;
            }
            throw new EvalError(l.Syntax, "run-time argument: local '" + l.Local.Name + "' (only a local with one initializer and no other write, or a foreach variable)");
        }

        /// <summary>Review round 3: the first use of a variable (local or parameter) inside scope that could change or leak
        /// the value the extraction read: kind "array" allows a foreach collection, an element read, .Length and a direct
        /// HookHub argument; kind "designator" (a HookHub designator result) and kind "other" (any other mutable value)
        /// allow a direct HookHub argument (and, for "other", a null test). Null kind = an immutable value, no check.</summary>
        SyntaxNode MutableUse(ISymbol variable, SyntaxNode scope, string kind)
        {
            if (kind == null || scope == null) return null;
            var model = Model(scope.SyntaxTree);
            foreach (var id in scope.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                if (id.Identifier.ValueText != variable.Name) continue;
                if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol?.OriginalDefinition, variable.OriginalDefinition)) continue;
                SyntaxNode e = id;
                while (e.Parent is ParenthesizedExpressionSyntax) e = e.Parent;
                if (e.Parent is ArgumentSyntax arg && arg.RefKindKeyword.IsKind(SyntaxKind.None) && arg.Parent?.Parent is InvocationExpressionSyntax call &&
                    model.GetSymbolInfo(call).Symbol is IMethodSymbol cm && IsHookHub(cm)) continue;
                if (kind == "array")
                {
                    if (e.Parent is ForEachStatementSyntax fs && fs.Expression == e) continue;
                    // review round 5 (findings D3, D4): an element read decided on the operation tree (not an element passed to
                    // an `in` parameter without the keyword, not one inside a deconstruction target)
                    if (e.Parent is ElementAccessExpressionSyntax ea && ea.Expression == e && ElementUse(model, ea) == null) continue;
                    if (e.Parent is MemberAccessExpressionSyntax len && len.Expression == e && len.Name.Identifier.ValueText == "Length" && !IsWriteTarget(len)) continue;
                }
                if (kind == "other" && e is ExpressionSyntax ex && IsNullTest(ex)) continue;
                return id;
            }
            return null;
        }

        /// <summary>M1 B5a: the reflection member types a target or event designator returns (MethodBase, MethodInfo,
        /// ConstructorInfo, EventInfo). Such a value cannot change in place: which member it names is fixed when it is made.</summary>
        static bool ImmutableMemberType(ITypeSymbol t)
        {
            var k = t == null ? null : TypeKey(t);
            return k == "System.Reflection.MethodBase" || k == "System.Reflection.MethodInfo" || k == "System.Reflection.ConstructorInfo" || k == "System.Reflection.EventInfo";
        }

        /// <summary>M1 B5a (the first ported parts; false reject of the SRC pattern `MethodInfo target=null; try { target =
        /// typeof(T).GetMethod(..); harmony.Patch(target, ..); } catch { if (target != null) harmony.Unpatch(target, ..); }`):
        /// the value of a local of a member type (ImmutableMemberType) whose initializer and plain assignments are all null but
        /// exactly one, which is a target or event designator result. That one value is the only one the local can hold where
        /// it is not null; a null at the install makes HookHub throw (ArgumentNullException, fail closed). Any other write
        /// (compound, `??=`, a deconstruction), a by-reference use (deny-list byref-value), two designator writes or a value
        /// that is neither null nor a target or event designator result fails the build.</summary>
        Val EvalNullOrOneDesignator(ILocalSymbol local, VariableDeclaratorSyntax vd, Env env)
        {
            var body = BodyOperation(vd);
            if (body == null) throw new EvalError(vd, "local '" + local.Name + "': its method body is not bound");
            var writes = new List<(SyntaxNode At, IOperation Value)> { (vd.Initializer.Value, Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value)) };
            foreach (var d in body.Descendants())
            {
                var k = WriteOf(d, x => x is ILocalReferenceOperation lr && SymbolEqualityComparer.Default.Equals(lr.Local, local));
                if (k == null) continue;
                if (k == "byref") throw new EvalError(d.Syntax, "deny-list byref-value: local '" + local.Name + "' feeds a HookHub argument but is passed or aliased by reference (an in/ref readonly alias can be written through; build/deny-list.tsv, D-M1-30)");
                if (!(d is ISimpleAssignmentOperation s) || s.IsRef) throw new EvalError(d.Syntax, "local '" + local.Name + "' feeds a HookHub argument but is written other than by a plain assignment");
                writes.Add((d.Syntax, s.Value));
            }
            Val one = null;
            foreach (var (at, value) in writes)
            {
                var v = Eval(value, env, false);
                if (IsNull(v)) continue;
                if (!(v is TargetV) && !(v is EventV)) throw new EvalError(at, "local '" + local.Name + "' feeds a HookHub argument and is assigned again; only null and one target or event designator result may be written to it");
                if (one != null) throw new EvalError(at, "local '" + local.Name + "' feeds a HookHub argument but is assigned two designator results");
                one = v;
            }
            return one ?? throw new EvalError(vd, "local '" + local.Name + "' feeds a HookHub argument but is only ever null");
        }

        /// <summary>M1 B5a (part 14's `static EventInfo Hook`): the value of a static field of a member type
        /// (ImmutableMemberType) declared in the current part: every write of it in the compilation (a private field: the
        /// trees of its type; any other: every tree, as ArrayFieldMisuse) is a plain assignment or its initializer, all null
        /// but exactly one target or event designator result, which is the value. A by-reference use, any other write, two
        /// designator writes, a non-designator value, or a string constant in parts/ equal to the field's name (a reflective
        /// write by name) fails the build. The designator is evaluated where it is written, with no helper level.</summary>
        Val EvalMemberField(IFieldReferenceOperation f)
        {
            var field = f.Field.OriginalDefinition;
            var vd = field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax;
            if (vd == null || !partOf.TryGetValue(vd.SyntaxTree, out var fp) || fp.Folder != cur.Folder)
                throw new EvalError(f.Syntax, "field " + field.Name + " is not declared in " + cur.Folder);
            var writes = new List<(SyntaxNode At, IOperation Value)>();
            if (vd.Initializer != null) writes.Add((vd.Initializer.Value, Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value)));
            var trees = field.DeclaredAccessibility == Accessibility.Private
                ? field.ContainingType.OriginalDefinition.DeclaringSyntaxReferences.Select(r => r.SyntaxTree).Distinct().ToList()
                : comp.SyntaxTrees.ToList();
            foreach (var tree in trees)
            {
                SemanticModel model = null;
                foreach (var id in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if (id.Identifier.ValueText != field.Name) continue;
                    model = model ?? Model(tree);
                    if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol?.OriginalDefinition, field)) continue;
                    SyntaxNode node = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id ? ma : id;
                    var op = model.GetOperation(node);
                    if (op == null || !WrittenOrAliased(op)) continue;
                    var e = op;
                    while (e.Parent is IParenthesizedOperation) e = e.Parent;
                    if (e.Parent is ISimpleAssignmentOperation s && !s.IsRef && s.Target == e) { writes.Add((s.Syntax, s.Value)); continue; }
                    throw new EvalError(id, "field " + field.Name + " feeds a HookHub argument but is written other than by a plain assignment, or used by reference (deny-list byref-value)");
                }
            }
            var named = NamedByString(field);
            if (named != null) throw new EvalError(named, "the string \"" + field.Name + "\" names field " + field.Name + " that feeds a HookHub argument; a reflective write by that name would change the extracted value");
            Val one = null;
            foreach (var (at, value) in writes)
            {
                var v = Eval(value, new Env(), false);
                if (IsNull(v)) continue;
                if (!(v is TargetV) && !(v is EventV)) throw new EvalError(at, "field " + field.Name + " feeds a HookHub argument; only null and one target or event designator result may be written to it");
                if (one != null) throw new EvalError(at, "field " + field.Name + " feeds a HookHub argument but is assigned two designator results");
                one = v;
            }
            return one ?? throw new EvalError(f.Syntax, "field " + field.Name + " feeds a HookHub argument but is only ever null");
        }

        /// <summary>The kind of check MutableUse applies to a helper parameter, from its declared type: strings, System.Type,
        /// enums, primitives and nullable ones are immutable (null); arrays are "array"; anything else "other".</summary>
        static string ParameterKind(IParameterSymbol p)
        {
            var t = p.Type;
            // review round 4: an array of a mutable element type (Type[][], HarmonyMethod[]) is "other" (only a HookHub
            // argument or a null test; its elements could change through an element read)
            if (t is IArrayTypeSymbol a) return a.Rank == 1 && ImmutableType(a.ElementType) ? "array" : "other";
            // M1 B5b (false reject of the first helper that takes its target typed: CoopDiagHooks.Patch(harmony, key,
            // HookHub.Method(..), ..) also reads Harmony.GetPatchInfo(original), SRC CoopDiagHooks.cs:115): a parameter of a
            // member type (MethodBase, MethodInfo, ConstructorInfo, EventInfo) cannot change in place, as for the B5a locals
            // and fields (EvalNullOrOneDesignator); ParameterWritten still refuses a write or a by-reference use of it
            if (ImmutableMemberType(t)) return null;
            return ImmutableType(t) ? null : "other";
        }

        Val EvalField(IFieldReferenceOperation f)
        {
            var field = f.Field.OriginalDefinition;
            var vd = field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax;
            if (!field.IsStatic || !field.IsReadOnly || vd?.Initializer == null)
                throw new EvalError(f.Syntax, "field " + field.Name + " must be static readonly with an initializer");
            if (!partOf.TryGetValue(vd.SyntaxTree, out var fp) || fp.Folder != cur.Folder)
                throw new EvalError(f.Syntax, "field " + field.Name + " is not declared in " + cur.Folder);
            CheckImmutableArray(field.Type, f.Syntax);   // review round 4: (c) arrays of (a) values only
            var misuse = ArrayFieldMisuse(field);
            if (misuse != null) throw new EvalError(misuse, ByRefPrefix(misuse) + "static readonly array " + field.Name + " is written, taken by reference or passed on; only foreach and element reads may use it");
            // review round 4 (minor finding D8): a reflective write by name (`GetField("Names").GetValue(null)[0] = ...`)
            // would change the extracted elements; a string constant equal to the field's name anywhere in parts/ fails
            var named = NamedByString(field);
            if (named != null) throw new EvalError(named, "the string \"" + field.Name + "\" names static readonly array " + field.Name + " that feeds a HookHub argument; a reflective write by that name would change the extracted value");
            return Eval(Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value), new Env(), true);
        }

        /// <summary>The first use of an array field other than a foreach collection, an element read or .Length. Review
        /// finding "cross-part array writes": a private field is searched in the trees that declare its type, any other
        /// field in every tree of the compilation (another part, src/ or legacy/ may write it).</summary>
        SyntaxNode ArrayFieldMisuse(IFieldSymbol field)
        {
            if (misuseOf.TryGetValue(field, out var known)) return known;
            var trees = field.DeclaredAccessibility == Accessibility.Private
                ? field.ContainingType.OriginalDefinition.DeclaringSyntaxReferences.Select(r => r.SyntaxTree).Distinct().ToList()
                : comp.SyntaxTrees.ToList();
            SyntaxNode found = null;
            foreach (var tree in trees)
            {
                found = ArrayFieldMisuse(field, tree);
                if (found != null) break;
            }
            misuseOf[field] = found;
            return found;
        }
        readonly Dictionary<IFieldSymbol, SyntaxNode> misuseOf = new Dictionary<IFieldSymbol, SyntaxNode>(SymbolEqualityComparer.Default);

        /// <summary>The first outermost string constant in any parts/ tree that equals the field's name (a const declaration
        /// is exempt, its uses are checked), or null.</summary>
        SyntaxNode NamedByString(IFieldSymbol field)
        {
            if (namedBy.TryGetValue(field, out var known)) return known;
            SyntaxNode found = null;
            foreach (var ps in input.Parts)
            {
                var pm = Model(ps.Tree);
                foreach (var e in ps.Tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>())
                {
                    var cv = pm.GetConstantValue(e);
                    if (!cv.HasValue || !(cv.Value is string s) || s != field.Name) continue;
                    if (e.Parent is ExpressionSyntax pe && pm.GetConstantValue(pe).HasValue) continue;
                    if (e.Parent is EqualsValueClauseSyntax ev && ev.Parent is VariableDeclaratorSyntax vdc && pm.GetDeclaredSymbol(vdc) is ISymbol vs &&
                        ((vs is IFieldSymbol vf && vf.IsConst) || (vs is ILocalSymbol vl && vl.IsConst))) continue;
                    found = e; break;
                }
                if (found != null) break;
            }
            namedBy[field] = found;
            return found;
        }
        readonly Dictionary<IFieldSymbol, SyntaxNode> namedBy = new Dictionary<IFieldSymbol, SyntaxNode>(SymbolEqualityComparer.Default);

        SyntaxNode ArrayFieldMisuse(IFieldSymbol field, SyntaxTree tree)
        {
            SemanticModel model = null;
            foreach (var id in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (id.Identifier.ValueText != field.Name) continue;
                model = model ?? Model(tree);
                if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol?.OriginalDefinition, field)) continue;
                var node = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id ? (ExpressionSyntax)ma : id;
                if (node.Parent is ForEachStatementSyntax fs && fs.Expression == node) continue;
                // review round 5 (findings D1, D2b): an element read decided on the operation tree
                if (node.Parent is ElementAccessExpressionSyntax ea && ea.Expression == node && ElementUse(model, ea) == null) continue;
                if (node.Parent is MemberAccessExpressionSyntax len && len.Expression == node && len.Name.Identifier.ValueText == "Length") continue;
                return id;
            }
            return null;
        }

        /// <summary>Review round 5: how an array element access is used, on the operation tree: null = a read; "byref" = taken
        /// by reference (a ref/out/in/ref readonly argument with or without the keyword, a ref local, a ref return, its
        /// address; deny-list row byref-value); "write" = assigned, incremented or a deconstruction target.</summary>
        string ElementUse(SemanticModel model, ElementAccessExpressionSyntax ea)
        {
            var op = model.GetOperation(ea);
            if (!(op is IArrayElementReferenceOperation)) return IsWriteTarget(ea) ? "write" : null;
            if (!WrittenOrAliased(op)) return null;
            var e = op;
            while (e.Parent is IConditionalOperation co && co.IsRef) e = co;
            while (e.Parent is IParenthesizedOperation) e = e.Parent;
            var k = e.Parent is IArgumentOperation || e.Parent is IVariableInitializerOperation || e.Parent is IAddressOfOperation || e.Parent is IReturnOperation ||
                    (e.Parent is ISimpleAssignmentOperation s && s.IsRef && s.Value == e) ? "byref" : "write";
            elementUseKind[ea] = k;
            return k;
        }
        readonly Dictionary<SyntaxNode, string> elementUseKind = new Dictionary<SyntaxNode, string>();
        /// <summary>"deny-list byref-value: " when the misuse node is an element taken by reference (ElementUse).</summary>
        string ByRefPrefix(SyntaxNode misuse)
        {
            var ea = misuse?.Parent as ElementAccessExpressionSyntax ?? misuse?.Parent?.Parent as ElementAccessExpressionSyntax;
            return ea != null && elementUseKind.TryGetValue(ea, out var k) && k == "byref" ? "deny-list byref-value: " : "";
        }

        static bool IsWriteTarget(ExpressionSyntax e) =>
            (e.Parent is AssignmentExpressionSyntax a && a.Left == e) ||
            e.Parent is PrefixUnaryExpressionSyntax || e.Parent is PostfixUnaryExpressionSyntax ||
            (e.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None)) ||
            e.Parent is RefExpressionSyntax;

        /// <summary>The first write of a local other than its declarator, or null.</summary>
        SyntaxNode LocalWritten(ILocalSymbol local, SyntaxNode declarator) => LocalWrite(local, declarator).At;

        /// <summary>The first write of a local (or foreach variable) inside the method that declares it, with its kind:
        /// "write" (an assignment) or "byref" (review round 5, deny-list row byref-value: the variable passed by reference,
        /// `in`/`ref readonly` included with or without the keyword, a ref local or ref return of it, its address).</summary>
        (SyntaxNode At, string Kind) LocalWrite(ILocalSymbol local, SyntaxNode declarator)
        {
            var body = BodyOperation(declarator);
            if (body == null) return (declarator, "write");
            foreach (var d in body.Descendants())
            {
                var k = WriteOf(d, x => x is ILocalReferenceOperation lr && SymbolEqualityComparer.Default.Equals(lr.Local, local));
                if (k != null) return (d.Syntax, k);
            }
            return (null, null);
        }

        /// <summary>M1 B7a: the declaration with a body of a method or a local function (the syntax node whose operation tree
        /// is the body), or null.</summary>
        static SyntaxNode HelperBody(IMethodSymbol m) =>
            m?.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).FirstOrDefault(x =>
                (x is BaseMethodDeclarationSyntax b && (b.Body != null || b.ExpressionBody != null)) ||
                (x is LocalFunctionStatementSyntax l && (l.Body != null || l.ExpressionBody != null)));

        /// <summary>The first write of a parameter of method m inside its body, or null.</summary>
        string ParameterWritten(IMethodSymbol m)
        {
            // M1 B7a: also a local function (a D-M1-23 helper since B7a); before, its declaration was not found here and a
            // write of its parameter went unseen (it could not be a helper then)
            var decl = HelperBody(m);
            if (decl == null) return null;
            var body = Model(decl.SyntaxTree).GetOperation(decl);
            if (body == null) return null;
            foreach (var d in body.Descendants())
            {
                IParameterSymbol hit = null;
                var k = WriteOf(d, x => { if (x is IParameterReferenceOperation pr && SymbolEqualityComparer.Default.Equals(pr.Parameter.ContainingSymbol.OriginalDefinition, m)) { hit = pr.Parameter; return true; } return false; });
                if (k != null) return (hit?.Name ?? "?") + (k == "byref" ? " by reference (deny-list byref-value)" : "");
            }
            return null;
        }

        /// <summary>Whether operation d writes a variable isTarget recognises. Review finding "ref-alias writes": taking a
        /// `ref` to the variable (a ref local's initialiser, a ref reassignment `r = ref n`, either branch of a ref
        /// conditional) counts as a write, since the alias can change it.</summary>
        static bool Writes(IOperation d, Func<IOperation, bool> isTarget) => WriteOf(d, isTarget) != null;

        /// <summary>null, "write" or "byref". Review round 5 (finding "values passed by reference are accepted"; deny-list row
        /// byref-value): every by-reference argument counts (Ref, Out, In, RefReadOnlyParameter: an `in` alias can be written
        /// through Unsafe.AsRef, and an `in` parameter takes the variable by reference without the keyword), and so do a ref
        /// return of it and its address.</summary>
        static string WriteOf(IOperation d, Func<IOperation, bool> isTarget)
        {
            bool Aliased(IOperation v) => v != null && (isTarget(v) || (v is IConditionalOperation co && co.IsRef && (Aliased(co.WhenTrue) || Aliased(co.WhenFalse))) ||
                                                        (v is IParenthesizedOperation po && Aliased(po.Operand)));
            IOperation target = null;
            switch (d)
            {
                case IVariableDeclaratorOperation vd when vd.Symbol.RefKind != RefKind.None: return Aliased(vd.Initializer?.Value) ? "byref" : null;
                case ISimpleAssignmentOperation s when s.IsRef: return Aliased(s.Value) ? "byref" : isTarget(s.Target) ? "write" : null;
                case ISimpleAssignmentOperation s: target = s.Target; break;
                case ICompoundAssignmentOperation c: target = c.Target; break;
                case ICoalesceAssignmentOperation ca: target = ca.Target; break;
                case IIncrementOrDecrementOperation i: target = i.Target; break;
                case IAddressOfOperation ao: return isTarget(ao.Reference) ? "byref" : null;
                case IArgumentOperation a when a.Parameter != null && a.Parameter.RefKind != RefKind.None: return Aliased(a.Value) ? "byref" : null;
                case IReturnOperation r when ReturnsByRef(r): return Aliased(r.ReturnedValue) ? "byref" : null;
                case IDeconstructionAssignmentOperation da: return da.Target.Descendants().Any(isTarget) ? "write" : null;
                // review round 6 (findings E1-E3, e-makeref-*): __makeref(x) takes x by reference (a TypedReference); the deny
                // row typed-reference bans the construct, this names the value it would write
                case var mk when mk.Syntax is MakeRefExpressionSyntax: return mk.ChildOperations.Any(Aliased) ? "byref" : null;
            }
            return target != null && isTarget(target) ? "write" : null;
        }

        IOperation BodyOperation(SyntaxNode inside)
        {
            foreach (var a in inside.AncestorsAndSelf())
            {
                if (a is BaseMethodDeclarationSyntax || a is AccessorDeclarationSyntax || a is LocalFunctionStatementSyntax || a is AnonymousFunctionExpressionSyntax)
                {
                    var op = Model(a.SyntaxTree).GetOperation(a);
                    if (op != null && !(a is LocalFunctionStatementSyntax) && !(a is AnonymousFunctionExpressionSyntax)) return op;
                }
            }
            foreach (var a in inside.AncestorsAndSelf())
                if (a is LocalFunctionStatementSyntax || a is AnonymousFunctionExpressionSyntax) return Model(a.SyntaxTree).GetOperation(a);
            return null;
        }

        Val EvalDesignator(IInvocationOperation inv, Env env)
        {
            visitedDesignators.Add(inv.Syntax);
            if (evaluatingInstall) installDesignators.Add(inv.Syntax);
            IOperation A(int ordinal) => inv.Arguments.FirstOrDefault(a => a.Parameter != null && a.Parameter.Ordinal == ordinal)?.Value;
            IOperation N(string name) => inv.Arguments.FirstOrDefault(a => a.Parameter != null && a.Parameter.Name == name)?.Value;
            var name = inv.TargetMethod.Name;
            switch (name)
            {
                case "Method":
                    {
                        var t = TypeArg(A(0), env, inv); var n = StrArg(A(1), env, inv);
                        if (n == null) throw NullName(inv);
                        return MethodTarget(t, n, TypesArg(A(2), env, inv), inv);
                    }
                case "Ctor":
                    {
                        var t = TypeArg(A(0), env, inv); var ts = TypesArg(A(1), env, inv);
                        var nt = t as INamedTypeSymbol ?? throw new EvalError(inv.Syntax, "HookHub.Ctor needs a named type");
                        if (ts == null) CheckUniqueAnyAccess(nt, null, inv);
                        var c = Pick(nt.InstanceConstructors.Where(x => !x.IsImplicitlyDeclared || nt.InstanceConstructors.Length == 1).ToList(), ts);
                        return Resolve(nt, ".ctor", c, ts, inv);
                    }
                case "Getter":
                case "Setter":
                    {
                        var t = TypeArg(A(0), env, inv) as INamedTypeSymbol; var n = StrArg(A(1), env, inv);
                        if (t == null || n == null) throw new EvalError(inv.Syntax, "HookHub." + name + "(typeof(T), nameof(T.P)) expected");
                        var props = t.GetMembers(n).OfType<IPropertySymbol>().ToList();
                        var acc = props.Count == 1 ? (name == "Getter" ? props[0].GetMethod : props[0].SetMethod) : null;
                        return Resolve(t, (name == "Getter" ? "get_" : "set_") + n, acc == null ? new List<IMethodSymbol>() : new List<IMethodSymbol> { acc }, null, inv);
                    }
                case "Explicit":
                    {
                        var iface = TypeArg(A(0), env, inv) as INamedTypeSymbol; var n = StrArg(A(1), env, inv); var impl = TypeArg(A(2), env, inv) as INamedTypeSymbol;
                        if (iface == null || n == null || impl == null) throw new EvalError(inv.Syntax, "HookHub.Explicit(typeof(I), nameof(I.M), typeof(T)) expected");
                        var c = impl.GetMembers().OfType<IMethodSymbol>().Where(x => x.ExplicitInterfaceImplementations.Any(e => e.Name == n &&
                            SymbolEqualityComparer.Default.Equals(e.ContainingType.OriginalDefinition, iface.OriginalDefinition))).ToList();
                        if (c.Count == 1) return new TargetV { Key = TypeKey(impl) + "::" + c[0].Name + "(" + Params(c[0]) + ")", Form = "typed", Method = c[0] };
                        if (InSource(impl) || c.Count > 1) throw new EvalError(inv.Syntax, "HookHub.Explicit: " + c.Count + " explicit implementations of " + TypeKey(iface) + "." + n + " in " + TypeKey(impl));
                        return new TargetV { Key = TypeKey(impl) + "::" + TypeKey(iface) + "." + n + "(*)", Form = "deferred" };
                    }
                case "Dccm":
                    {
                        var a = StrArg(A(0), env, inv); var b = StrArg(A(1), env, inv); var c = StrArg(A(2), env, inv);
                        if (a == null || b == null || c == null) throw new EvalError(inv.Syntax, "HookHub.Dccm needs three constant strings");
                        return new TargetV { Key = "dccm:" + a + "::" + b + "(" + c + ")", Form = "dccm" };
                    }
                case "Nested":
                    {
                        var t = TypeArg(A(0), env, inv); var pre = StrArg(A(1), env, inv);
                        if (pre == null) throw new EvalError(inv.Syntax, "HookHub.Nested needs a constant prefix");
                        return new TargetV { Key = TypeKey(t) + "::" + pre + "*", Form = "nested" };
                    }
                case "Event":
                    {
                        var t = TypeArg(A(0), env, inv) as INamedTypeSymbol; var n = StrArg(A(1), env, inv);
                        if (t == null || n == null) throw new EvalError(inv.Syntax, "HookHub.Event(typeof(T), nameof(T.E)) expected");
                        if (!t.GetMembers(n).OfType<IEventSymbol>().Any() && InSource(t)) throw new EvalError(inv.Syntax, "event " + TypeKey(t) + "." + n + " not found");
                        return new EventV { Key = "event:" + TypeKey(t) + "::" + n };
                    }
                default: // Prefix, Postfix, Finalizer, Transpiler
                    {
                        var t = TypeArg(A(0), env, inv) as INamedTypeSymbol; var n = StrArg(A(1), env, inv);
                        if (n == null) throw NullName(inv);
                        if (t == null || !InPart(t, cur)) throw new EvalError(inv.Syntax, "HookHub." + name + ": the patch method type must be declared in " + cur.Folder);
                        var ms = t.GetMembers(n).OfType<IMethodSymbol>().Where(x => x.MethodKind == MethodKind.Ordinary).ToList();
                        if (ms.Count != 1) throw new EvalError(inv.Syntax, "HookHub." + name + ": " + (ms.Count == 0 ? "no method " : "overloaded method ") + TypeKey(t) + "::" + n);
                        if (!ms[0].IsStatic) throw new EvalError(inv.Syntax, "HookHub." + name + ": " + TypeKey(t) + "::" + n + " must be static");
                        return new PatchV
                        {
                            Kind = name.ToLowerInvariant(), Method = ms[0].OriginalDefinition, MethodKey = MethodKey(ms[0]),
                            Priority = Scalar(N("priority"), env, inv), Before = StrList(N("before"), env, inv), After = StrList(N("after"), env, inv),
                        };
                    }
            }
        }

        /// <summary>Review round 4 (finding "null-name designators"): the platform contract is one: every HookHub designator
        /// returns its member or throws, never null. A name that evaluates to null would make HookHub throw at install, so
        /// it fails the build; "no patch method" is written `name == null ? null : HookHub.Prefix(t, name)` (the CoopDiag
        /// helper shape), which never calls the designator with null.</summary>
        static EvalError NullName(IInvocationOperation inv) => new EvalError(inv.Syntax, "HookHub." + inv.TargetMethod.Name + " with a name that is null here: designators throw on a null name (platform contract); write `name == null ? null : HookHub." + inv.TargetMethod.Name + "(...)`");

        ITypeSymbol TypeArg(IOperation op, Env env, IInvocationOperation inv)
        {
            var v = Eval(op, env, false);
            if (v is TypeV t && !t.ByRef) return t.Type;
            throw new EvalError(op?.Syntax ?? inv.Syntax, "typeof(...) expected in HookHub." + inv.TargetMethod.Name + (v is TypeV ? " (a by-reference type declares no member)" : ""));
        }

        string StrArg(IOperation op, Env env, IInvocationOperation inv)
        {
            var v = Eval(op, env, false);
            if (IsNull(v)) return null;
            if (v is ConstV c && c.Value is string s) return s;
            throw new EvalError(op?.Syntax ?? inv.Syntax, "a constant string or nameof(...) expected in HookHub." + inv.TargetMethod.Name);
        }

        List<TypeV> TypesArg(IOperation op, Env env, IInvocationOperation inv)
        {
            if (op == null) return null;
            var v = Eval(op, env, false);
            if (IsNull(v)) return null;
            if (v is ArrayV a && a.Items.All(x => x is TypeV))
            {
                if (a.Items.Count == 0) return null;
                var list = a.Items.Cast<TypeV>().ToList();
                // M1 B3c (gap G-B3-9): typeof(void) alone names the parameterless overload (HookHub.TypesMatch); next to other
                // types it is an error, as at run time
                if (list.Count > 1 && list.Any(x => x.Type.SpecialType == SpecialType.System_Void))
                    throw new EvalError(op.Syntax, "typeof(void) names the parameterless overload only as the one argument type");
                if (list.Any(x => x.ByRef && x.Type.SpecialType == SpecialType.System_Void))
                    throw new EvalError(op.Syntax, "typeof(void).MakeByRefType() is no parameter type");
                return list;
            }
            throw new EvalError(op.Syntax, "argument types must be typeof(...) values");
        }

        /// <summary>M1 B3c (gap G-B3-9): the argument types are exactly typeof(void): the parameterless overload.</summary>
        static bool NoParameters(List<TypeV> types) => types != null && types.Count == 1 && !types[0].ByRef && types[0].Type.SpecialType == SpecialType.System_Void;

        /// <summary>The key text of an argument type ("System.Double&amp;" for a by-reference one, as Params writes it).</summary>
        static string ArgTypeKey(TypeV t) => TypeKey(t.Type) + (t.ByRef ? "&" : "");

        string Scalar(IOperation op, Env env, IInvocationOperation inv)
        {
            if (op == null) return "-";
            var v = Eval(op, env, false);
            if (IsNull(v)) return "-";
            if (v is ConstV c) return Convert.ToString(c.Value, CultureInfo.InvariantCulture);
            throw new EvalError(op.Syntax, "a constant expected");
        }

        string StrList(IOperation op, Env env, IInvocationOperation inv)
        {
            if (op == null) return "-";
            var v = Eval(op, env, false);
            if (IsNull(v)) return "-";
            if (v is ConstV c && c.Value is string s) return s;
            if (v is ArrayV a && a.Items.All(x => x is ConstV cv && cv.Value is string)) return a.Items.Count == 0 ? "-" : string.Join(",", a.Items.Select(x => (string)((ConstV)x).Value));
            throw new EvalError(op.Syntax, "constant strings expected");
        }

        // M1 B5b (gap G-B5-1): a by-reference parameter (out, ref, in) matches only a by-reference argument type and a by-value
        // parameter only a by-value one, as HookHub.TypesMatch compares ParameterType at run time
        static List<IMethodSymbol> Pick(List<IMethodSymbol> candidates, List<TypeV> types)
        {
            if (types == null) return candidates;
            if (NoParameters(types)) return candidates.Where(m => m.Parameters.Length == 0).ToList();
            return candidates.Where(m => m.Parameters.Length == types.Count &&
                m.Parameters.Select((p, i) => (p.RefKind != RefKind.None) == types[i].ByRef && SymbolEqualityComparer.Default.Equals(p.Type, types[i].Type)).All(x => x)).ToList();
        }

        TargetV MethodTarget(ITypeSymbol t, string n, List<TypeV> types, IInvocationOperation inv)
        {
            var nt = t as INamedTypeSymbol ?? throw new EvalError(inv.Syntax, "HookHub.Method needs a named type");
            var c = Pick(nt.GetMembers(n).OfType<IMethodSymbol>().Where(m => m.MethodKind != MethodKind.Constructor && m.MethodKind != MethodKind.StaticConstructor).ToList(), types);
            if (types == null) CheckUniqueAnyAccess(nt, n, inv);
            return Resolve(nt, n, c, types, inv);
        }

        /// <summary>Review finding "name-only targets on referenced types resolve against public members only": the
        /// compilation imports only the public members of a referenced assembly, so a name-only target (no argument types)
        /// on a metadata type is checked for uniqueness among its declared methods of ANY access in a second, tree-less
        /// compilation over the same references with MetadataImportOptions.All (the contract of the header). n = null
        /// checks the instance constructors. The parameterless overload of an overloaded method is named with typeof(void)
        /// as the one argument type (M1 B3c, gap G-B3-9; an empty Type[] still means "no types given").</summary>
        void CheckUniqueAnyAccess(INamedTypeSymbol t, string n, IInvocationOperation inv)
        {
            if (InSource(t)) return;
            var def = t.OriginalDefinition;
            var mr = comp.GetMetadataReference(def.ContainingAssembly);
            if (mr == null) return;
            allAccess = allAccess ?? CSharpCompilation.Create("TwinCells.PartsPass.AllAccess", null, comp.References, comp.Options.WithMetadataImportOptions(MetadataImportOptions.All));
            var full = def.ContainingAssembly == null ? null : (allAccess.GetAssemblyOrModuleSymbol(mr) as IAssemblySymbol)?.GetTypeByMetadataName(MetadataFullName(def));
            if (full == null) return;
            int count = n == null
                ? full.InstanceConstructors.Length
                : full.GetMembers(n).OfType<IMethodSymbol>().Count(m => m.MethodKind != MethodKind.Constructor && m.MethodKind != MethodKind.StaticConstructor);
            if (count > 1)
                throw new EvalError(inv.Syntax, "target " + TypeKey(t) + "::" + (n ?? ".ctor") + " is ambiguous among its declared " + (n == null ? "constructors" : "methods") + " of any access (" + count + "); pass the argument types");
        }
        CSharpCompilation allAccess;

        static string MetadataFullName(INamedTypeSymbol t) => t.ContainingType != null
            ? MetadataFullName(t.ContainingType) + "+" + t.MetadataName
            : (t.ContainingNamespace == null || t.ContainingNamespace.IsGlobalNamespace ? "" : t.ContainingNamespace.ToDisplayString() + ".") + t.MetadataName;

        TargetV Resolve(INamedTypeSymbol t, string name, List<IMethodSymbol> c, List<TypeV> types, IInvocationOperation inv)
        {
            if (c.Count == 1) return new TargetV { Key = TypeKey(t) + "::" + name + "(" + Params(c[0]) + ")", Form = "typed", Method = c[0].OriginalDefinition };
            if (c.Count > 1) throw new EvalError(inv.Syntax, "target " + TypeKey(t) + "::" + name + " is ambiguous (" + c.Count + " overloads); pass the argument types");
            string given = types == null ? "*" : NoParameters(types) ? "" : string.Join(",", types.Select(ArgTypeKey));
            if (InSource(t)) throw new EvalError(inv.Syntax, "target " + TypeKey(t) + "::" + name + (types == null ? "" : "(" + given + ")") + " not found");
            // A type from a reference whose member is not visible to the compiler: resolved by G-PATCH on the DLL side.
            return new TargetV { Key = TypeKey(t) + "::" + name + "(" + given + ")", Form = "deferred" };
        }

        // ---------------------------------------------------------------- installs
        sealed class Row
        {
            public PartSource Part; public string Kind, Owner, Site; public TargetV Target; public EventV Event; public PatchV Patch;
            public IMethodSymbol Counted;
            public string TargetKey => Target?.Key ?? Event?.Key;
            public string MethodKeyText => Patch?.MethodKey ?? MethodKey(Counted);
        }

        /// <summary>Expands foreach items and helper call sites. Review round 3 (finding "helperExpansions double-counts"):
        /// only the expansions of the installs count (count = true), each distinct one once: a helper call site once per
        /// helper, a foreach item once per call site context.</summary>
        List<(Env Env, T Value)> Expand<T>(Func<Env, T> f, SyntaxNode at, bool count)
        {
            var output = new List<(Env, T)>();
            void Go(Env e, int depth)
            {
                if (depth > 64) throw new EvalError(at, "HookHub argument expansion is too deep");
                T v;
                try { v = f(e); }
                catch (NeedForeach nf)
                {
                    var where = nf.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                    for (int i = 0; i < nf.Items.Count; i++)
                    {
                        if (count && foreachSeen.Add((where == null ? "?" : Loc(where) + "@" + where.SpanStart) + "#" + i + "@" + (e.CallSite == null ? "-" : Loc(e.CallSite.Syntax) + "@" + e.CallSite.Syntax.SpanStart)))
                            report.ForeachExpansions++;
                        Go(e.Bind(nf.Local, nf.Items[i]), depth + 1);
                    }
                    return;
                }
                catch (NeedHelper nh)
                {
                    var helper = (nh.Parameter.ContainingSymbol as IMethodSymbol)?.OriginalDefinition;
                    CheckHelper(helper, nh.Parameter, nh.At);
                    var sites = calls.TryGetValue(helper, out var s) ? s.Where(x => partOf.TryGetValue(x.Syntax.SyntaxTree, out var sp) && sp.Folder == cur.Folder).ToList() : new List<IInvocationOperation>();
                    if (sites.Count == 0) throw new EvalError(nh.At, "helper " + MethodKey(helper) + " has no call site in " + cur.Folder);
                    foreach (var cs in sites)
                    {
                        if (count && helperSitesSeen.Add(Loc(cs.Syntax) + "@" + cs.Syntax.SpanStart + "\t" + MethodKey(helper)))
                        {
                            report.HelperExpansions++;
                            report.HelperSites.Add(Loc(cs.Syntax) + "\t" + MethodKey(helper));
                        }
                        Go(e.WithHelper(helper, cs), depth + 1);
                    }
                    return;
                }
                output.Add((e, v));
            }
            try { Go(new Env { AllowHelper = true }, 0); }
            catch (EvalError ee) { Error(ee.At ?? at, ee.Message); output.Clear(); }
            return output;
        }

        void CheckHelper(IMethodSymbol helper, IParameterSymbol p, SyntaxNode at)
        {
            // M1 B7a (parts 23 and 24: SRC installs through a local function `void Patch(MethodBase target, string prefix, ...)`
            // declared in Install and called only there, CoopBranchVisibilityPatch.cs:114-131, ComboFixPatch.cs:210-219): a
            // local function of a part method is a D-M1-23 (b) helper with the same rules as a private static one (direct
            // calls only, no parameter written or passed by reference, the call sites expanded one level deep); it is private
            // to its method by construction, so the access test does not apply. Its captured variables are not parameters and
            // are evaluated as the locals they are. A lambda stays refused.
            if (helper == null || (helper.MethodKind != MethodKind.Ordinary && helper.MethodKind != MethodKind.LocalFunction))
                throw new EvalError(at, "run-time argument: parameter '" + p.Name + "' of " + Describe(p.ContainingSymbol) + " (a lambda cannot be a D-M1-23 helper)");
            if (!helperVerdict.TryGetValue(helper, out var kind))
            {
                kind = null;
                if (helper.MethodKind == MethodKind.Ordinary && (!helper.IsStatic || helper.DeclaredAccessibility != Accessibility.Private)) kind = "access";
                else if (!InPart(helper.ContainingType, cur)) kind = "part";
                else
                {
                    var w = ParameterWritten(helper);
                    if (w != null) kind = "writes:" + w;
                    else if (UsedAsValue(helper)) kind = "group";
                }
                helperVerdict[helper] = kind;
            }
            if (kind == null) { CheckHelperParameter(helper, p); return; }
            string msg = kind == "access" ? "helper " + MethodKey(helper) + " must be private static to expand its parameter '" + p.Name + "' (D-M1-23 b)"
                : kind == "part" ? "helper " + MethodKey(helper) + " is not declared in " + cur.Folder
                : kind.StartsWith("writes:", StringComparison.Ordinal) && kind.EndsWith(" by reference (deny-list byref-value)", StringComparison.Ordinal)
                    ? "deny-list byref-value: helper " + MethodKey(helper) + " passes or aliases its parameter '" + kind.Substring(7, kind.Length - 7 - " by reference (deny-list byref-value)".Length) +
                      "' by reference (an in/ref readonly alias can be written through; build/deny-list.tsv, D-M1-30); the call-site value would not be the value used"
                : kind.StartsWith("writes:", StringComparison.Ordinal) ? "helper " + MethodKey(helper) + " assigns its parameter '" + kind.Substring(7) + "'; the call-site value would not be the value used"
                : "helper " + MethodKey(helper) + " is used as a method group; only direct calls can be expanded";
            throw new EvalError(at, msg);
        }

        /// <summary>Review round 3 (finding D4: `names[0] = "Gamma"` inside the helper): every helper parameter an expansion
        /// reads holds the call-site value only while the helper body does not change it; an array parameter is used only
        /// as a foreach collection, an element read, .Length or a direct HookHub argument; another mutable one only as a
        /// HookHub argument or in a null test. Checked for each parameter the expansion evaluates (cached).</summary>
        void CheckHelperParameter(IMethodSymbol helper, IParameterSymbol p)
        {
            var key = p.OriginalDefinition;
            if (!paramMisuse.TryGetValue(key, out var misuse))
            {
                var pk = ParameterKind(key);
                // M1 B7a: a local function helper's body is its LocalFunctionStatementSyntax (HelperBody)
                var body = HelperBody(helper);
                misuse = pk == null || body == null ? null : MutableUse(key, body, pk);
                paramMisuse[key] = misuse;
            }
            if (misuse != null)
                throw new EvalError(misuse, ByRefPrefix(misuse) + "helper " + MethodKey(helper) + " parameter '" + p.Name + "' holds " + (ParameterKind(key) == "array" ? "an array that the helper writes or passes on" : "a mutable value that the helper uses other than as a HookHub argument") + "; the call-site value would not be the installed one");
        }
        readonly Dictionary<IParameterSymbol, SyntaxNode> paramMisuse = new Dictionary<IParameterSymbol, SyntaxNode>(SymbolEqualityComparer.Default);

        bool UsedAsValue(IMethodSymbol m) => References(m).Any(r => r.Use == "value");

        /// <summary>Every syntactic reference to method m in the trees of the current part (or of every part: the
        /// multi-target guard, review round 3), with its use: call, nameof, value.</summary>
        IEnumerable<(SyntaxNode Node, string Use)> References(IMethodSymbol m, bool allParts = false)
        {
            foreach (var ps in input.Parts.Where(p => allParts || p.Folder == cur.Folder))
            {
                var model = Model(ps.Tree);
                foreach (var id in ps.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (id.Identifier.ValueText != m.Name) continue;
                    var info = model.GetSymbolInfo(id);
                    var hit = info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray();
                    if (!hit.Any(s => SymbolEqualityComparer.Default.Equals(s.OriginalDefinition, m))) continue;
                    ExpressionSyntax e = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id ? ma : (ExpressionSyntax)id;
                    if (e.Parent is InvocationExpressionSyntax ie && ie.Expression == e) { yield return (id, "call"); continue; }
                    if (id.Ancestors().OfType<InvocationExpressionSyntax>().Any(x => x.Expression is IdentifierNameSyntax n && n.Identifier.ValueText == "nameof" && model.GetOperation(x) is INameOfOperation))
                    { yield return (id, "nameof"); continue; }
                    yield return (id, "value");
                }
            }
        }

        void EvaluateInstalls()
        {
            evaluatingInstall = true;
            try { EvaluateInstallsCore(); } finally { evaluatingInstall = false; }
        }
        /// <summary>Review round 4: the designators an extracted install consumes (its arguments, through locals, helper
        /// parameters and conditionals), by syntax node; a multi-target name is accepted only inside one of them.</summary>
        readonly HashSet<SyntaxNode> installDesignators = new HashSet<SyntaxNode>();
        bool evaluatingInstall;

        void EvaluateInstallsCore()
        {
            foreach (var (inv, ps) in installs)
            {
                cur = ps;
                var site = MemberKey(inv.Syntax);
                foreach (var (env, list) in Expand(e => EvalInstall(inv, e), inv.Syntax, true))
                {
                    foreach (var r in list)
                    {
                        r.Part = ps;
                        r.Site = env.Helper == null ? site : MemberKey(env.CallSite.Syntax) + ">" + MethodKey(env.Helper);
                        rows.Add(r);
                    }
                }
            }
        }

        /// <summary>Review round 4: a designator written as an install's argument, directly or as a branch of `?:`/`??` (an
        /// untaken branch such as `post == null ? null : HookHub.Postfix(t, post)` at every call site): its value can go
        /// nowhere but into that install.</summary>
        bool InsideInstallArguments(SyntaxNode designator)
        {
            if (installSyntax == null) installSyntax = new HashSet<SyntaxNode>(installs.Select(i => i.Op.Syntax));
            SyntaxNode e = designator;
            while (e.Parent is ParenthesizedExpressionSyntax || (e.Parent is ConditionalExpressionSyntax ce && (ce.WhenTrue == e || ce.WhenFalse == e)) ||
                   (e.Parent is BinaryExpressionSyntax be && be.IsKind(SyntaxKind.CoalesceExpression))) e = e.Parent;
            return e.Parent is ArgumentSyntax arg && arg.Parent?.Parent is InvocationExpressionSyntax outer && installSyntax.Contains(outer);
        }
        HashSet<SyntaxNode> installSyntax;

        void EvaluateStandaloneDesignators()
        {
            foreach (var (inv, ps) in designators)
            {
                if (visitedDesignators.Contains(inv.Syntax) || InsideInstallArguments(inv.Syntax)) continue;
                cur = ps;
                Expand(e => EvalDesignator(inv, e), inv.Syntax, false);
            }
            // review round 3: HookHub.Unpatch / HookHub.Remove are not extracted, but take the part's own constant ModuleId
            foreach (var (inv, ps) in uninstalls)
            {
                cur = ps;
                var arg = inv.Arguments.FirstOrDefault(a => a.Parameter != null && TypeKey(a.Parameter.Type) == PartsPass.ModuleIdType);
                try { CheckModule(arg, new Env(), inv); }
                catch (EvalError ee) { Error(ee.At ?? inv.Syntax, ee.Message); }
            }
        }

        List<Row> EvalInstall(IInvocationOperation inv, Env env)
        {
            IArgumentOperation ByType(string key) => inv.Arguments.FirstOrDefault(a => a.Parameter != null && TypeKey(a.Parameter.Type) == key);
            CheckModule(ByType(PartsPass.ModuleIdType), env, inv);
            var list = new List<Row>();
            if (inv.TargetMethod.Name == "Patch")
            {
                var tv = Eval(ByType("System.Reflection.MethodBase")?.Value, env, false) as TargetV
                    ?? throw new EvalError(inv.Syntax, "HookHub.Patch: the target must be a HookHub target designator (Method, Ctor, Getter, Setter, Explicit, Dccm, Nested)");
                var owner = OwnerOf(ByType("HarmonyLib.Harmony")?.Value, env, 0);
                foreach (var a in inv.Arguments.Where(x => x.Parameter != null && TypeKey(x.Parameter.Type) == "HarmonyLib.HarmonyMethod").OrderBy(x => x.Parameter.Ordinal))
                {
                    var kind = a.Parameter.Name;
                    if (Array.IndexOf(PatchKinds, kind) < 0) throw new EvalError(inv.Syntax, "HookHub.Patch parameter '" + kind + "' is not prefix/postfix/transpiler/finalizer");
                    var v = Eval(a.Value, env, false);
                    if (IsNull(v)) continue;
                    var pv = v as PatchV ?? throw new EvalError(a.Value.Syntax, "the " + kind + " argument must be HookHub." + Cap(kind) + "(typeof(T), nameof(T.M), ...)");
                    if (pv.Kind != kind) throw new EvalError(a.Value.Syntax, "HookHub." + Cap(pv.Kind) + " passed as the " + kind);
                    list.Add(new Row { Kind = kind, Target = tv, Patch = pv, Owner = owner, Counted = kind == "transpiler" ? null : pv.Method });
                }
                if (list.Count == 0) throw new EvalError(inv.Syntax, "HookHub.Patch without a patch method");
            }
            else if (inv.TargetMethod.Name == "ReversePatch")
            {
                // M1 B3a (gap G-B3-8): HookHub.ReversePatch(ModuleId, original, standin). The original is a target designator;
                // the stand-in is HookHub.Method(typeof(T), nameof(T.M)) of a static method of this part (Harmony replaces its
                // body with a copy of the original, so it gets no counter and needs no subfeatures.tsv row)
                var mbs = inv.Arguments.Where(a => a.Parameter != null && TypeKey(a.Parameter.Type) == "System.Reflection.MethodBase").OrderBy(a => a.Parameter.Ordinal).ToList();
                if (mbs.Count != 2) throw new EvalError(inv.Syntax, "HookHub.ReversePatch(ModuleId, original, standin) expected");
                var tv = Eval(mbs[0].Value, env, false) as TargetV
                    ?? throw new EvalError(inv.Syntax, "HookHub.ReversePatch: the original must be a HookHub target designator (Method, Ctor, Getter, Setter, Explicit, Dccm, Nested)");
                var sv = Eval(mbs[1].Value, env, false) as TargetV;
                if (sv?.Method == null || !InPart(sv.Method.ContainingType, cur) || sv.Method.MethodKind != MethodKind.Ordinary || !sv.Method.IsStatic)
                    throw new EvalError(inv.Syntax, "HookHub.ReversePatch: the stand-in must be HookHub.Method(typeof(T), nameof(T.M)) of a static method in " + cur.Folder);
                list.Add(new Row { Kind = "reverse", Target = tv, Owner = "-", Counted = null,
                    Patch = new PatchV { Kind = "reverse", Method = sv.Method.OriginalDefinition, MethodKey = MethodKey(sv.Method), Priority = "-", Before = "-", After = "-" } });
            }
            else
            {
                var ev = Eval(ByType("System.Reflection.EventInfo")?.Value, env, false) as EventV
                    ?? throw new EvalError(inv.Syntax, "HookHub.AddEvent: the event must be HookHub.Event(typeof(T), nameof(T.E))");
                var probe = Eval(ByType("System.Reflection.MethodBase")?.Value, env, false);
                IMethodSymbol counted;
                if (!IsNull(probe))
                {
                    var pt = probe as TargetV;
                    if (pt?.Method == null || !InPart(pt.Method.ContainingType, cur) || pt.Method.MethodKind != MethodKind.Ordinary)
                        throw new EvalError(inv.Syntax, "HookHub.AddEvent: the probe must be HookHub.Method(typeof(T), nameof(T.M)) of a method in " + cur.Folder);
                    // review round 6 (finding "AddEvent probe is not tied to the handler"): the counter goes where the hook runs:
                    // a method-group handler is its own probe; a lambda handler calls its probe; any other handler (a
                    // DynamicMethod delegate) names its probe in a reviewed addevent-probe row of build/partspass-rules.tsv
                    var why = ProbeTie(ByType("System.Delegate")?.Value, pt.Method.OriginalDefinition, ev);
                    if (why != null) throw new EvalError(inv.Syntax, "HookHub.AddEvent: the probe " + MethodKey(pt.Method) + " " + why + "; the counter would count a method the hook never runs (D-M1-03)");
                    counted = pt.Method;
                }
                else
                {
                    counted = HandlerMethod(ByType("System.Delegate")?.Value);
                    if (counted == null)
                    {
                        // M1 B8a (migration design 1.4 item 7, cross-module takeover; SRC CoopFrameFix/PlayerTint.cs:158-164): a part
                        // that took another module's handler off an event (HookHub.Remove, journaled as a takeover) may give that
                        // same handler back with HookHub.AddEvent and no probe, but only inside the part method a reviewed
                        // addevent-giveback row names for that event. The handler is the other module's delegate: it counts in
                        // that module's own probe, so the give-back is not extracted (no counter, no subfeatures.tsv row), as an
                        // uninstall is not; HookHub journals it as this module's (late) native record.
                        var host = inv.Syntax.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                        var hostSym = host == null ? null : Model(host.SyntaxTree).GetDeclaredSymbol(host) as IMethodSymbol;
                        if (hostSym != null && InPart(hostSym.ContainingType, cur) && inv.Syntax.Ancestors().OfType<LocalFunctionStatementSyntax>().FirstOrDefault() == null &&
                            !inv.Syntax.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().Any() && ruleSets["addevent-giveback"].Contains(ev.Key + ">" + MethodKey(hostSym)))
                            return list;
                        throw new EvalError(inv.Syntax, "HookHub.AddEvent: the handler is not a method group of " + cur.Folder + "; pass a probe (or, for the give-back of a taken-over handler, an addevent-giveback row " +
                            ev.Key + ">" + (hostSym == null ? "?" : MethodKey(hostSym)) + " in build/partspass-rules.tsv)");
                    }
                }
                list.Add(new Row { Kind = "native", Event = ev, Counted = counted.OriginalDefinition, Owner = "-" });
            }
            return list;
        }

        void CheckModule(IArgumentOperation arg, Env env, IInvocationOperation inv)
        {
            if (arg == null) throw new EvalError(inv.Syntax, "HookHub." + inv.TargetMethod.Name + " has no " + PartsPass.ModuleIdType + " parameter");
            var v = Eval(arg.Value, env, false) as ConstV;
            if (v?.Value == null) throw new EvalError(arg.Value.Syntax, "the ModuleId must be a constant");
            if (Convert.ToInt32(v.Value, CultureInfo.InvariantCulture) != cur.Number)
                throw new EvalError(arg.Value.Syntax, "ModuleId " + v.Value + " in " + cur.Folder + " (expected " + cur.Number + ")");
            var op = arg.Value;
            while (op is IConversionOperation c) op = c.Operand;
            if (op is IFieldReferenceOperation f && f.Field.Name != cur.ModuleId)
                throw new EvalError(arg.Value.Syntax, "ModuleId." + f.Field.Name + " in " + cur.Folder);
        }

        /// <summary>Review round 6: null when the probe is tied to the handler (the handler's own method group, or a method a
        /// lambda handler's body calls, or the probe of a reviewed addevent-probe row for this event); the reason
        /// otherwise.</summary>
        string ProbeTie(IOperation handler, IMethodSymbol probe, EventV ev)
        {
            var h = handler;
            while (h is IConversionOperation c) h = c.Operand;
            if (h is IDelegateCreationOperation dc)
            {
                if (dc.Target is IMethodReferenceOperation mr)
                    return SymbolEqualityComparer.Default.Equals(mr.Method.OriginalDefinition, probe) ? null : "is not the handler " + MethodKey(mr.Method) + " (a method-group handler is its own probe; omit the probe)";
                if (dc.Target is IAnonymousFunctionOperation af)
                    return af.Body.Descendants().OfType<IInvocationOperation>().Any(x => SymbolEqualityComparer.Default.Equals(x.TargetMethod.OriginalDefinition, probe))
                        ? null : "is not called by the lambda handler";
            }
            return ruleSets["addevent-probe"].Contains(ev.Key + ">" + MethodKey(probe)) ? null
                : "is not tied to the handler '" + Short(handler?.Syntax) + "' (no addevent-probe row " + ev.Key + ">" + MethodKey(probe) + " in build/partspass-rules.tsv)";
        }

        IMethodSymbol HandlerMethod(IOperation op)
        {
            while (op is IConversionOperation c) op = c.Operand;
            if (op is IDelegateCreationOperation dc && dc.Target is IMethodReferenceOperation mr &&
                mr.Method.MethodKind == MethodKind.Ordinary && InPart(mr.Method.ContainingType, cur)) return mr.Method;
            return null;
        }

        /// <summary>Owner id of the Harmony instance, when it can be read statically (informational; '?' otherwise).</summary>
        string OwnerOf(IOperation op, Env env, int depth)
        {
            if (op == null || depth > 4) return "?";
            switch (op)
            {
                case IConversionOperation c: return OwnerOf(c.Operand, env, depth);
                case IObjectCreationOperation oc when TypeKey(oc.Type) == "HarmonyLib.Harmony" && oc.Arguments.Length >= 1:
                    { var cv = oc.Arguments[0].Value.ConstantValue; return cv.HasValue && cv.Value is string s ? s : "?"; }
                case ILocalReferenceOperation l:
                    {
                        if (l.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax vd && vd.Initializer != null && LocalWritten(l.Local, vd) == null)
                            return OwnerOf(Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value), env, depth + 1);
                        return "?";
                    }
                case IFieldReferenceOperation f when f.Field.IsStatic && f.Field.IsReadOnly:
                    {
                        if (f.Field.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax vd && vd.Initializer != null)
                            return OwnerOf(Model(vd.SyntaxTree).GetOperation(vd.Initializer.Value), new Env(), depth + 1);
                        return "?";
                    }
                case IParameterReferenceOperation p:
                    {
                        var pm = (p.Parameter.ContainingSymbol as IMethodSymbol)?.OriginalDefinition;
                        if (env.Helper != null && SymbolEqualityComparer.Default.Equals(pm, env.Helper))
                        {
                            var a = env.CallSite.Arguments.FirstOrDefault(x => x.Parameter != null && x.Parameter.Ordinal == p.Parameter.Ordinal);
                            return a == null ? "?" : OwnerOf(a.Value, env.Caller(), depth + 1);
                        }
                        if (pm == null || pm.MethodKind != MethodKind.Ordinary || ParameterWritten(pm) != null || !calls.TryGetValue(pm, out var sites) || sites.Count == 0) return "?";
                        string found = null;
                        foreach (var cs in sites)
                        {
                            var a = cs.Arguments.FirstOrDefault(x => x.Parameter != null && x.Parameter.Ordinal == p.Parameter.Ordinal);
                            var o = a == null ? "?" : OwnerOf(a.Value, new Env(), depth + 1);
                            if (o == "?" || (found != null && found != o)) return "?";
                            found = o;
                        }
                        return found ?? "?";
                    }
            }
            return "?";
        }

        // ---------------------------------------------------------------- transpilers (D-M1-22)
        /// <summary>M1 B7a (gap G3-P-4: part 23's DownedLevelTestTranspiler is one method installed on two targets, slots 13 and
        /// 14): the reported slots of each transpiler method, ascending. A reported transpiler with more than one install (one
        /// build/transpilers.tsv row per target) must declare `System.Reflection.MethodBase __originalMethod` (Harmony passes
        /// the method being rebuilt), which its report carries: PlanMatched rewrites its Matched(n) to Matched(first slot, n,
        /// __originalMethod) and HookHub.Matched resolves the row of that target (HookHub.cs). A reported and a selfAsserted
        /// row of one method stay an error.</summary>
        Dictionary<IMethodSymbol, List<int>> CrossCheckTranspilers(List<TRow> tsv)
        {
            var slots = new Dictionary<IMethodSymbol, List<int>>(SymbolEqualityComparer.Default);
            var modes = new Dictionary<IMethodSymbol, string>(SymbolEqualityComparer.Default);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rows.Where(x => x.Kind == "transpiler"))
            {
                var key = r.Part.Folder + "\t" + r.Patch.MethodKey + "\t" + r.Target.Key;
                if (!seen.Add(key)) continue;
                report.Transpilers++;
                var match = tsv.Where(t => t.Part == r.Part.Folder && t.Transpiler == r.Patch.MethodKey && t.Target == r.Target.Key).ToList();
                if (match.Count != 1) { errors.Add(r.Part.Folder + ": transpiler " + r.Patch.MethodKey + " on " + r.Target.Key + " has " + match.Count + " build/transpilers.tsv rows (exactly 1 expected)"); continue; }
                var t = match[0]; t.Used = true;
                if (modes.TryGetValue(r.Patch.Method, out var mode) && mode != t.Mode)
                    errors.Add("build/transpilers.tsv:" + t.Line + ": transpiler " + t.Transpiler + " has a reported and a selfAsserted install");
                modes[r.Patch.Method] = t.Mode;
                if (t.Mode == "reported")
                {
                    if (!slots.TryGetValue(r.Patch.Method, out var list)) slots[r.Patch.Method] = list = new List<int>();
                    if (!list.Contains(t.Slot)) list.Add(t.Slot);
                    list.Sort();
                    if (list.Count == 2 && OriginalMethodParameter(r.Patch.Method) == null)
                        errors.Add("build/transpilers.tsv:" + t.Line + ": reported transpiler " + t.Transpiler + " has more than one install but no parameter `System.Reflection.MethodBase __originalMethod`; its report must name the target it rebuilt (gap G3-P-4)");
                }
            }
            foreach (var t in tsv)
            {
                if (t.Mode == "reported") report.Reported++; else report.SelfAsserted++;
                // M1 B3a: a row of a part that is not built yet is not cross-checked (the batch that ports the part does it)
                if (t.Mode == "reported" && !t.Used && builtFolders.Contains(t.Part)) errors.Add("build/transpilers.tsv:" + t.Line + ": stale row: no HookHub.Patch installs " + t.Transpiler + " on " + t.Target + " in " + t.Part);
            }
            return slots;
        }

        void PlanMatched(Dictionary<IMethodSymbol, List<int>> slots)
        {
            var reportedWithCall = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            foreach (var (inv, ps) in matched)
            {
                cur = ps;
                var owner = EnclosingMethod(inv.Syntax);
                if (owner == null || !slots.TryGetValue(owner, out var list)) { Error(inv.Syntax, "HookHub.Matched outside a reported transpiler of build/transpilers.tsv"); continue; }
                if (inv.TargetMethod.Parameters.Length != 1) { Error(inv.Syntax, "write HookHub.Matched(n); the build inserts the slot"); continue; }
                // M1 B7a (gap G3-P-4): a transpiler with a row per target reports Matched(first slot, n, __originalMethod); the
                // call stands in the method's own body (not a lambda or local function), where __originalMethod is its parameter
                if (list.Count > 1)
                {
                    if (OriginalMethodParameter(owner) == null || inv.Syntax.Ancestors().Any(a => a is AnonymousFunctionExpressionSyntax || a is LocalFunctionStatementSyntax))
                    { Error(inv.Syntax, "HookHub.Matched of a transpiler with more than one install must stand in the method's own body, which declares MethodBase __originalMethod (gap G3-P-4)"); continue; }
                    matchedOriginal.Add(inv.Syntax);
                }
                matchedSlots[inv.Syntax] = list[0];
                reportedWithCall.Add(owner);
                report.MatchedRewrites++;
            }
            foreach (var kv in slots.OrderBy(k => k.Value[0]))
                if (!reportedWithCall.Contains(kv.Key)) errors.Add("reported transpiler " + MethodKey(kv.Key) + " (slot " + string.Join(",", kv.Value) + ") never calls HookHub.Matched(n)");
        }

        /// <summary>M1 B7a (gap G3-P-4): the method's own parameter `System.Reflection.MethodBase __originalMethod`, or null.</summary>
        static IParameterSymbol OriginalMethodParameter(IMethodSymbol m) =>
            m?.Parameters.FirstOrDefault(p => p.Name == "__originalMethod" && p.RefKind == RefKind.None && TypeKey(p.Type) == "System.Reflection.MethodBase");

        /// <summary>The declared method (not a lambda or local function) that contains a node.</summary>
        IMethodSymbol EnclosingMethod(SyntaxNode n)
        {
            var decl = n.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
            return decl == null ? null : (Model(decl.SyntaxTree).GetDeclaredSymbol(decl) as IMethodSymbol)?.OriginalDefinition;
        }

        // ---------------------------------------------------------------- counters (D-M1-03)
        internal sealed class CounterAction { public int Slot, TargetCount; public bool ReturnsVoid; }

        sealed class Counted
        {
            public IMethodSymbol Method; public PartSource Part; public string Key; public int Slot; public bool Multi;
            public List<(string Kind, string Target)> Uses = new List<(string, string)>();
        }

        List<Counted> PlanCounters(List<TRow> tsv)
        {
            var map = new Dictionary<IMethodSymbol, Counted>(SymbolEqualityComparer.Default);
            void Add(IMethodSymbol m, PartSource p, string kind, string target)
            {
                if (!map.TryGetValue(m, out var c)) map[m] = c = new Counted { Method = m, Part = p, Key = MethodKey(m) };
                if (!c.Uses.Contains((kind, target))) c.Uses.Add((kind, target));
            }
            foreach (var r in rows.Where(x => x.Counted != null)) Add(r.Counted, r.Part, r.Kind == "native" ? "probe" : r.Kind, r.TargetKey);
            foreach (var t in tsv.Where(x => x.Used))
            {
                var p = input.Parts.First(x => x.Folder == t.Part);
                foreach (var h in t.Helpers)
                {
                    var m = FindPartMethod(t.Part, h);
                    if (m == null) { errors.Add("build/transpilers.tsv:" + t.Line + ": helper " + h + " is not exactly one method of " + t.Part); continue; }
                    report.Helpers++;
                    Add(m, p, "helper", t.Target);
                }
            }
            // M1 B3a (gap G-B3-7): a transpiler helper that build/transpilers.tsv lists for several transpilers of its part (the
            // listing is the review) has one counter key whose target joins their targets with '|' (ordinal order): code that
            // several transpilers inject cannot tell which target it runs in. A helper with any other use stays an error below.
            foreach (var c in map.Values)
            {
                if (c.Uses.Count < 2 || !c.Uses.All(u => u.Kind == "helper")) continue;
                var joined = string.Join("|", c.Uses.Select(u => u.Target).Distinct().OrderBy(x => x, StringComparer.Ordinal));
                c.Uses.Clear();
                c.Uses.Add(("helper", joined));
            }
            // Preserve the published Difficulty counter slots when adding the guide.
            var list = map.Values.OrderBy(c => c.Part.Folder == "31-CoopGuide" ? int.MaxValue : c.Part.Number)
                .ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            int slot = 0;
            foreach (var c in list)
            {
                c.Slot = ++slot;
                cur = c.Part;
                if (!keys.Add(c.Key)) errors.Add(c.Part.Folder + ": counted method name " + c.Key + " is overloaded; counted methods are keyed by Type::Name");
                var decl = c.Method.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<MethodDeclarationSyntax>().FirstOrDefault(d => d.Body != null || d.ExpressionBody != null);
                if (decl == null || !partOf.ContainsKey(decl.SyntaxTree)) { errors.Add(c.Part.Folder + ": counted method " + c.Key + " has no method body under parts/"); continue; }
                if (c.Method.IsAsync || HasYield(decl.Body, decl.ExpressionBody)) { Error(decl, "counted method " + c.Key + " is an iterator or async method; its counter would run late"); continue; }
                // review round 4 (finding "counter keys merge different install routes or kinds of one method"): keys are
                // <kind>/<target> (migration design 1.4 item 10). A counted method has one use, or several Harmony
                // prefix/postfix/finalizer uses on distinct targets (one sub-slot each); a Harmony use next to a native probe
                // or a transpiler-helper use, or two kinds on one target, would share a key
                if (c.Uses.Count > 1 && !(c.Uses.All(u => u.Kind == "prefix" || u.Kind == "postfix" || u.Kind == "finalizer") && c.Uses.Select(u => u.Target).Distinct().Count() == c.Uses.Count))
                { Error(decl, "counted method " + c.Key + " has " + c.Uses.Count + " uses (" + string.Join(", ", c.Uses.Select(u => u.Kind + " " + u.Target)) + ") that would share a counter key; a method serves several targets only as a Harmony prefix/postfix/finalizer, each target once (split it)"); continue; }
                var harmonyTargets = c.Uses.Where(u => u.Kind == "prefix" || u.Kind == "postfix" || u.Kind == "finalizer").Select(u => u.Target).Distinct().ToList();
                c.Multi = harmonyTargets.Count > 1;
                var action = new CounterAction { Slot = c.Slot, ReturnsVoid = c.Method.ReturnsVoid };
                if (c.Multi)
                {
                    action.TargetCount = harmonyTargets.Count;
                    report.MultiTargetMethods++;
                    report.MultiTarget.Add(c.Key + "\t" + harmonyTargets.Count);
                    report.SubSlots += harmonyTargets.Count + 1;
                    if (c.Method.IsGenericMethod || c.Method.ReturnsByRef || c.Method.ReturnsByRefReadonly ||
                        c.Method.Parameters.Any(x => x.IsParams || x.Name == "__tcCounterSub"))
                        Error(decl, "multi-target method " + c.Key + " must accept a trailing counter sub-slot and be callable from its generated entry");
                    if (c.Method.Parameters.Any(x => x.Name == "__originalMethod"))
                        Error(decl, "counted multi-target method " + c.Key + " requests __originalMethod on every call");
                    foreach (var (node, use) in References(c.Method, true))
                        if (use == "value") Error(node, "multi-target method " + c.Key + " is used as a method group; its counter sub-slot would not be supplied");
                        else if (use == "nameof" && !InsideDesignatorArgument(node) && !InsideHelperDesignatorArgument(node)) Error(node, "nameof(" + c.Method.Name + ") outside a HookHub designator: a reflective or emitted call of multi-target method " + c.Key + " would not supply its counter sub-slot");
                    // review round 3 (finding "multi-target guard misses most by-name lookups"): any string constant equal to the
                    // name, or naming it as "Type:Name" (AccessTools) or "Type.Name", anywhere in any part, as an argument of any
                    // call, an operand of ==, Equals or a pattern, inside lambdas, is a lookup the guard cannot follow, except
                    // inside a HookHub designator or an accepted helper call-site argument
                    foreach (var ps in input.Parts)
                    {
                        var pm = Model(ps.Tree);
                        foreach (var e in ps.Tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>())
                        {
                            var cv = pm.GetConstantValue(e);
                            if (!cv.HasValue || !(cv.Value is string s)) continue;
                            if (!(s == c.Method.Name || s.EndsWith(":" + c.Method.Name, StringComparison.Ordinal) || s.EndsWith("." + c.Method.Name, StringComparison.Ordinal))) continue;
                            if (e.Parent is ExpressionSyntax pe && pm.GetConstantValue(pe).HasValue) continue;   // the outermost constant only
                            if (e is InvocationExpressionSyntax ni && ni.Expression is IdentifierNameSyntax nn && nn.Identifier.ValueText == "nameof") continue;   // nameof: References above
                            if (e.Parent is EqualsValueClauseSyntax ev && ev.Parent is VariableDeclaratorSyntax vdc && pm.GetDeclaredSymbol(vdc) is ISymbol vs &&
                                ((vs is IFieldSymbol vf && vf.IsConst) || (vs is ILocalSymbol vl && vl.IsConst))) continue;   // a const declaration: its uses are checked
                            if (InsideDesignatorArgument(e) || InsideHelperDesignatorArgument(e)) continue;
                            Error(e, "the string \"" + s + "\" names multi-target method " + c.Key + " outside a HookHub designator; a reflective or emitted call by that name would not supply its counter sub-slot");
                        }
                    }
                }
                counters[decl] = action;
            }
            report.CounterSlots = list.Count;
            return list;
        }

        /// <summary>Review round 4 (finding "a nameof inside a standalone designator whose MethodBase or HarmonyMethod is then
        /// invoked"): a multi-target name is accepted only inside a designator that an extracted install consumes, or one
        /// passed directly to a HookHub uninstall (HookHub never invokes either); a standalone designator's result can be
        /// invoked or turned into a delegate without the generated sub-slot.</summary>
        bool InsideDesignatorArgument(SyntaxNode n)
        {
            foreach (var ie in n.Ancestors().OfType<InvocationExpressionSyntax>())
            {
                if (ie.Expression is IdentifierNameSyntax nm && nm.Identifier.ValueText == "nameof") continue;
                var op = Model(ie.SyntaxTree).GetOperation(ie) as IInvocationOperation;
                return op != null && IsDesignator(op.TargetMethod) && HookHubConsumed(ie);
            }
            return false;
        }
        bool HookHubConsumed(InvocationExpressionSyntax designator)
        {
            if (installDesignators.Contains(designator) || InsideInstallArguments(designator)) return true;
            SyntaxNode e = designator;
            while (e.Parent is ParenthesizedExpressionSyntax) e = e.Parent;
            if (e.Parent is ArgumentSyntax arg && arg.Parent?.Parent is InvocationExpressionSyntax outer && Model(outer.SyntaxTree).GetOperation(outer) is IInvocationOperation oop)
            {
                var role = HubRoleOf(oop.TargetMethod);
                return role == "uninstall" || role == "uninstall-native";
            }
            return false;
        }

        /// <summary>Review round 2: a nameof inside a D-M1-23 (b) helper call-site argument that an expansion consumed, when
        /// the helper parameter it binds to only feeds HookHub (CoopDiag's `pre: nameof(CoopDiagTimers.TimePre)` at 16 sites,
        /// CSF's `nameof(AdvertiseCapability)` at 2): HookHub selects the entry just as for a nameof inside a designator.</summary>
        bool InsideHelperDesignatorArgument(SyntaxNode n)
        {
            foreach (var a in n.AncestorsAndSelf())
                if (helperArgs.TryGetValue(a, out var p)) return ParameterFeedsHookHubOnly(p);
            return false;
        }

        /// <summary>Every reference to helper parameter p in the helper's body is an argument of a HookHub call (the nearest
        /// invocation whose argument list holds it) or one side of a null test (`p == null`, `p != null`, `p is null`,
        /// `p is not null`); so the name cannot reach a reflective lookup or an emitted call.</summary>
        bool ParameterFeedsHookHubOnly(IParameterSymbol p)
        {
            if (feedsHookHub.TryGetValue(p, out var known)) return known;
            bool ok = false;
            var decl = (p.ContainingSymbol as IMethodSymbol)?.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<BaseMethodDeclarationSyntax>()
                .FirstOrDefault(x => x.Body != null || x.ExpressionBody != null);
            if (decl != null)
            {
                var model = Model(decl.SyntaxTree);
                int uses = 0; ok = true;
                foreach (var id in decl.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if (id.Identifier.ValueText != p.Name || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol?.OriginalDefinition, p)) continue;
                    uses++;
                    if (IsNullTest(id)) continue;
                    // review round 4: an argument of a designator that an extracted install consumes (not any HookHub call:
                    // a standalone designator's result can be invoked)
                    var call = id.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault(x => x.ArgumentList.Span.Contains(id.Span));
                    if (call == null || !(model.GetOperation(call) is IInvocationOperation io) || !IsDesignator(io.TargetMethod) || !HookHubConsumed(call)) { ok = false; break; }
                }
                ok = ok && uses > 0;
            }
            feedsHookHub[p] = ok;
            return ok;
        }

        static bool IsNullTest(ExpressionSyntax e)
        {
            SyntaxNode x = e;
            while (x.Parent is ParenthesizedExpressionSyntax) x = x.Parent;
            if (x.Parent is BinaryExpressionSyntax b && (b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression)))
            {
                var other = b.Left == x ? b.Right : b.Left;
                return other.IsKind(SyntaxKind.NullLiteralExpression);
            }
            if (x.Parent is IsPatternExpressionSyntax ip && ip.Expression == x)
            {
                var pat = ip.Pattern is UnaryPatternSyntax u && u.IsKind(SyntaxKind.NotPattern) ? u.Pattern : ip.Pattern;
                return pat is ConstantPatternSyntax cp && cp.Expression.IsKind(SyntaxKind.NullLiteralExpression);
            }
            return false;
        }

        IMethodSymbol FindPartMethod(string folder, string key)
        {
            int i = key.LastIndexOf("::", StringComparison.Ordinal);
            string typeKey = key.Substring(0, i), name = key.Substring(i + 2);
            var found = new List<IMethodSymbol>();
            foreach (var ps in input.Parts.Where(p => p.Folder == folder))
            {
                var model = Model(ps.Tree);
                foreach (var td in ps.Tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                {
                    if (!(model.GetDeclaredSymbol(td) is INamedTypeSymbol t) || TypeKey(t) != typeKey) continue;
                    foreach (var m in t.GetMembers(name).OfType<IMethodSymbol>().Where(x => x.MethodKind == MethodKind.Ordinary))
                        if (!found.Any(f => SymbolEqualityComparer.Default.Equals(f, m))) found.Add(m.OriginalDefinition);
                }
            }
            return found.Count == 1 ? found[0] : null;
        }

        // ---------------------------------------------------------------- sub-features
        void CheckSubfeatures(List<SRow> subs)
        {
            var need = new SortedDictionary<string, string>(StringComparer.Ordinal); // part \t method -> kind
            // M1 B3a: a reverse-patch stand-in is no patch method or probe (its body is replaced; nothing counts it)
            foreach (var r in rows.Where(x => x.Kind != "reverse")) need[r.Part.Folder + "\t" + r.MethodKeyText] = r.Kind;
            foreach (var kv in need)
            {
                var k = kv.Key.Split('\t');
                var m = subs.Where(s => s.Source == "parts" && s.Part == k[0] && s.Method == k[1]).ToList();
                if (m.Count == 0) errors.Add(k[0] + ": " + kv.Value + " method " + k[1] + " has no build/subfeatures.tsv row");
                foreach (var s in m) s.Used = true;
            }
            foreach (var s in subs.Where(x => x.Source == "parts" && !x.Used))
                errors.Add("build/subfeatures.tsv:" + s.Line + ": stale row: " + s.Method + " is not a patch method or native probe of " + s.Part);
        }

        // ---------------------------------------------------------------- JIT parity (D-M1-04)
        internal enum JKind { Add, Merge, Already, Convert }
        internal sealed class JAction { public JKind Kind; public int List = -1, Attr = -1; }

        void PlanJitp(PartSource ps)
        {
            var model = Model(ps.Tree);
            foreach (var n in ps.Tree.GetRoot().DescendantNodes())
            {
                switch (n)
                {
                    case BaseMethodDeclarationSyntax md:
                        if (md.Body == null && md.ExpressionBody == null) { report.JitpNoBody++; break; }
                        if (md.Modifiers.Any(SyntaxKind.AsyncKeyword)) { Exempt("async", md); break; }
                        if (HasYield(md.Body, md.ExpressionBody)) { Exempt("iterator", md); break; }
                        // a partial method or (C# 14, review round 3) partial constructor whose declaring part carries
                        // [MethodImpl] would get a second one (CS0579)
                        if (md.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                            model.GetDeclaredSymbol(md) is IMethodSymbol ms && ms.PartialDefinitionPart != null &&
                            ms.PartialDefinitionPart.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<BaseMethodDeclarationSyntax>().Any(d => d != md && FindMethodImpl(d.AttributeLists, Model(d.SyntaxTree)).List >= 0))
                        { Error(md, "partial " + (md is ConstructorDeclarationSyntax ? "constructor" : "method") + " with [MethodImpl] on its declaring part; put it on the implementing part"); break; }
                        Plan(n, md.AttributeLists, model);
                        break;
                    case AccessorDeclarationSyntax ad:
                        if (ad.Body == null && ad.ExpressionBody == null)
                        {
                            var owner = ad.Parent?.Parent;
                            var sym = owner == null ? null : model.GetDeclaredSymbol(owner);
                            if (owner is EventDeclarationSyntax || sym == null || sym.IsAbstract || sym.IsExtern ||
                                (owner is BasePropertyDeclarationSyntax bp && bp.Modifiers.Any(SyntaxKind.PartialKeyword) && sym is IPropertySymbol prop && prop.PartialImplementationPart != null))
                            { report.JitpNoBody++; break; }
                        }
                        if (HasYield(ad.Body, ad.ExpressionBody)) { Exempt("iterator", ad); break; }
                        // review round 2: as for partial methods, an accessor of a partial property or indexer whose
                        // declaring part carries [MethodImpl] would get a second one (CS0579)
                        if (ad.Parent?.Parent is BasePropertyDeclarationSyntax pbp && pbp.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                            model.GetDeclaredSymbol(pbp) is IPropertySymbol pps && (pps.PartialDefinitionPart ?? (pps.PartialImplementationPart != null ? pps : null)) is IPropertySymbol pdef)
                        {
                            var defAcc = ad.Keyword.IsKind(SyntaxKind.GetKeyword) ? pdef.GetMethod : pdef.SetMethod;
                            if (defAcc != null && defAcc.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<AccessorDeclarationSyntax>()
                                    .Any(d => d != ad && FindMethodImpl(d.AttributeLists, Model(d.SyntaxTree)).List >= 0))
                            { Error(ad, "partial property accessor with [MethodImpl] on its declaring part; put it on the implementing part"); break; }
                        }
                        // review round 3: the same for an accessor of a partial event (C# 14) whose declaring part carries
                        // [method: MethodImpl] (searched in every declaration of the type: same name, partial, no accessors)
                        if (ad.Parent?.Parent is EventDeclarationSyntax pev && pev.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                            model.GetDeclaredSymbol(pev) is IEventSymbol evs &&
                            evs.ContainingType.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members)
                                .Any(mem => mem != pev && (mem is EventFieldDeclarationSyntax ef0 && ef0.Modifiers.Any(SyntaxKind.PartialKeyword) && ef0.Declaration.Variables.Any(v => v.Identifier.ValueText == evs.Name) &&
                                                           FindMethodImpl(ef0.AttributeLists, Model(ef0.SyntaxTree)).List >= 0)))
                        { Error(ad, "partial event accessor with [MethodImpl] on its declaring part; put it on the implementing part"); break; }
                        Plan(n, ad.AttributeLists, model);
                        break;
                    case PropertyDeclarationSyntax pd when pd.ExpressionBody != null:
                        jitp[n] = new JAction { Kind = JKind.Convert }; report.JitpMethods++; break;
                    case IndexerDeclarationSyntax id when id.ExpressionBody != null:
                        jitp[n] = new JAction { Kind = JKind.Convert }; report.JitpMethods++; break;
                    case EventFieldDeclarationSyntax ef:
                        foreach (var v in ef.Declaration.Variables) Exempt("field-like-event", v);
                        break;
                    case LocalFunctionStatementSyntax lf:
                        if (lf.Body == null && lf.ExpressionBody == null) { report.JitpNoBody++; break; }
                        if (lf.Modifiers.Any(SyntaxKind.AsyncKeyword)) { Exempt("async", lf); break; }
                        if (HasYield(lf.Body, lf.ExpressionBody)) { Exempt("iterator", lf); break; }
                        Plan(n, lf.AttributeLists, model);
                        break;
                    case AnonymousMethodExpressionSyntax am:
                        Exempt("anonymous-method", am); break;
                    case QueryExpressionSyntax qe:
                        // the clauses compile to lambdas with no syntax of their own, so they cannot be attributed (review finding)
                        Exempt("query-expression", qe); break;
                    case LambdaExpressionSyntax le:
                        if (le.Modifiers.Any(SyntaxKind.AsyncKeyword)) { Exempt("async", le); break; }
                        if (InExpressionTree(le, model)) { Exempt("expression-tree", le); break; }
                        Plan(n, le.AttributeLists, model);
                        break;
                    case TypeDeclarationSyntax td:
                        if (td.ParameterList != null) Exempt("primary-ctor", td);
                        // a record's compiler-made members (Equals, GetHashCode, ToString, PrintMembers, Deconstruct, the
                        // positional properties) have no syntax to attribute (review finding)
                        if (td is RecordDeclarationSyntax) Exempt("record-members", td);
                        if (!(td is InterfaceDeclarationSyntax))
                        {
                            foreach (var isStatic in new[] { false, true })
                            {
                                bool init = td.Members.Any(m => (m is FieldDeclarationSyntax f && f.Modifiers.Any(SyntaxKind.StaticKeyword) == isStatic && !f.Modifiers.Any(SyntaxKind.ConstKeyword) && f.Declaration.Variables.Any(v => v.Initializer != null)) ||
                                                                (m is PropertyDeclarationSyntax p && p.Modifiers.Any(SyntaxKind.StaticKeyword) == isStatic && p.Initializer != null));
                                bool ctor = td.Members.OfType<ConstructorDeclarationSyntax>().Any(c => c.Modifiers.Any(SyntaxKind.StaticKeyword) == isStatic);
                                if (init && !ctor) report.ImplicitInitializers++;
                            }
                        }
                        break;
                }
            }
        }

        /// <summary>Review round 3 (finding "simple-lambda rewrite changes text captured by [CallerArgumentExpression]"): a
        /// lambda or local function the pass rewrites must not lie inside an argument whose text a
        /// [CallerArgumentExpression] parameter of the called method captures (Debug.Assert under DEBUG, ThrowIf*, ...):
        /// the captured run-time string would change. Fails the build (SRC has no such capture).</summary>
        void CheckCallerArgumentExpressions()
        {
            foreach (var kv in jitp.Where(k => k.Value.Kind != JKind.Already && (k.Key is AnonymousFunctionExpressionSyntax || k.Key is LocalFunctionStatementSyntax)).ToList())
            {
                foreach (var arg in kv.Key.Ancestors().OfType<ArgumentSyntax>())
                {
                    if (!(Model(arg.SyntaxTree).GetOperation(arg) is IArgumentOperation ao) || ao.Parameter == null || !(ao.Parameter.ContainingSymbol is IMethodSymbol m)) continue;
                    var captured = m.Parameters.Any(q => q.GetAttributes().Any(a => a.AttributeClass != null && TypeKey(a.AttributeClass) == CallerArgumentExpressionType &&
                        a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Value as string == ao.Parameter.Name));
                    if (!captured) continue;
                    if (partOf.TryGetValue(kv.Key.SyntaxTree, out var ps)) cur = ps;
                    Error(kv.Key, "a lambda or local function inside an argument that [CallerArgumentExpression] of " + Describe(m) + " captures; the JIT-parity rewrite would change the captured text");
                    break;
                }
            }
        }

        void Plan(SyntaxNode node, SyntaxList<AttributeListSyntax> lists, SemanticModel model)
        {
            var (li, ai) = FindMethodImpl(lists, model);
            if (li >= 0)
            {
                var attr = lists[li].Attributes[ai];
                var first = attr.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals == null);
                int flags = 0;
                if (first != null) { var cv = model.GetConstantValue(first.Expression); if (cv.HasValue && cv.Value != null) flags = Convert.ToInt32(cv.Value, CultureInfo.InvariantCulture); }
                // AggressiveOptimization (0x200) with NoOptimization is a combination whose JIT behaviour is unknown
                // (review finding); Alpha2 has none, so a part may not ask for it
                if ((flags & 0x200) != 0) { Error(node, "[MethodImpl(AggressiveOptimization)] in parts/ conflicts with JIT parity (D-M1-04 adds NoOptimization)"); return; }
                if ((flags & JitpFlags) == JitpFlags) { jitp[node] = new JAction { Kind = JKind.Already }; report.JitpAlready++; return; }
                jitp[node] = new JAction { Kind = JKind.Merge, List = li, Attr = ai };
                report.JitpMerged++; report.JitpMethods++;
                return;
            }
            jitp[node] = new JAction { Kind = JKind.Add };
            report.JitpMethods++;
        }

        static (int List, int Attr) FindMethodImpl(SyntaxList<AttributeListSyntax> lists, SemanticModel model)
        {
            for (int li = 0; li < lists.Count; li++)
            {
                var al = lists[li];
                if (al.Target != null && al.Target.Identifier.ValueText != "method") continue;
                for (int ai = 0; ai < al.Attributes.Count; ai++)
                {
                    var ctor = model.GetSymbolInfo(al.Attributes[ai]).Symbol as IMethodSymbol;
                    if (ctor != null && TypeKey(ctor.ContainingType) == MethodImplType) return (li, ai);
                }
            }
            return (-1, -1);
        }

        void Exempt(string reason, SyntaxNode n)
        {
            report.JitpExempt.TryGetValue(reason, out var k);
            report.JitpExempt[reason] = k + 1;
            report.Exempt.Add(reason + "\t" + Loc(n));
        }

        static bool HasYield(SyntaxNode body, SyntaxNode expressionBody)
        {
            var root = body ?? expressionBody;
            return root != null && root.DescendantNodesAndSelf(x => !(x is LocalFunctionStatementSyntax) && !(x is AnonymousFunctionExpressionSyntax)).OfType<YieldStatementSyntax>().Any();
        }

        static bool InExpressionTree(SyntaxNode lambda, SemanticModel model)
        {
            foreach (var a in lambda.AncestorsAndSelf().OfType<AnonymousFunctionExpressionSyntax>())
            {
                for (var t = model.GetTypeInfo(a).ConvertedType as INamedTypeSymbol; t != null; t = t.BaseType)
                    if (TypeKey(t.OriginalDefinition) == "System.Linq.Expressions.Expression") return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- outputs
        void WriteData(List<Counted> counted)
        {
            var targets = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var lines = new List<(int, string)>();
            foreach (var r in rows)
            {
                if (r.Target != null) targets[r.Target.Key] = r.Target.Form; else targets[r.Event.Key] = "event";
                if (r.Kind == "native") report.NativeHooks++;
                lines.Add((r.Part.Number, string.Join("\t", r.Part.Folder, r.Kind, r.TargetKey, r.MethodKeyText, r.Owner ?? "?",
                    r.Patch?.Priority ?? "-", r.Patch?.Before ?? "-", r.Patch?.After ?? "-", r.Site)));
            }
            result.PatchTargets.AddRange(lines.Distinct().OrderBy(x => x.Item1).ThenBy(x => x.Item2, StringComparer.Ordinal).Select(x => x.Item2));
            report.Installs = result.PatchTargets.Count;
            report.Targets = targets.Count;
            report.TypedTargets = targets.Values.Count(v => v == "typed");
            report.DeferredTargets = targets.Values.Count(v => v == "deferred");
            report.DccmTargets = targets.Values.Count(v => v == "dccm");
            report.NestedTargets = targets.Values.Count(v => v == "nested");
            foreach (var c in counted)
            {
                if (!c.Multi)
                {
                    foreach (var u in c.Uses.OrderBy(u => u.Kind, StringComparer.Ordinal).ThenBy(u => u.Target, StringComparer.Ordinal))
                        result.PatchMethods.Add(string.Join("\t", c.Slot.ToString(CultureInfo.InvariantCulture), "-", c.Part.Folder, u.Kind, c.Key, u.Target));
                    continue;
                }
                var subs = c.Uses.Where(u => u.Kind == "prefix" || u.Kind == "postfix" || u.Kind == "finalizer").Select(u => u.Target).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();
                result.PatchMethods.Add(string.Join("\t", c.Slot.ToString(CultureInfo.InvariantCulture), "0", c.Part.Folder, "direct", c.Key, "-"));
                foreach (var u in c.Uses.OrderBy(u => subs.IndexOf(u.Target) < 0 ? 0 : subs.IndexOf(u.Target) + 1).ThenBy(u => u.Kind, StringComparer.Ordinal).ThenBy(u => u.Target, StringComparer.Ordinal))
                {
                    int sub = subs.IndexOf(u.Target) < 0 || !(u.Kind == "prefix" || u.Kind == "postfix" || u.Kind == "finalizer") ? 0 : subs.IndexOf(u.Target) + 1;
                    result.PatchMethods.Add(string.Join("\t", c.Slot.ToString(CultureInfo.InvariantCulture), sub.ToString(CultureInfo.InvariantCulture), c.Part.Folder, u.Kind, c.Key, u.Target));
                }
            }
        }

        void Rewrite()
        {
            var output = comp;
            foreach (var ps in input.Parts)
            {
                var root = ps.Tree.GetRoot();
                var newRoot = new Rewriter(this).Visit(root);
                if (newRoot == root) continue;
                var newTree = ps.Tree.WithRootAndOptions(newRoot, ps.Tree.Options);
                int before = BuildFacts.LineCount(ps.Tree), after = BuildFacts.LineCount(newTree);
                if (before != after) { errors.Add(ps.RelPath + ": internal: the parts pass changed the line count (" + before + " -> " + after + ")"); continue; }
                output = output.ReplaceSyntaxTree(ps.Tree, newTree);
                result.OldTrees.Add(ps.Tree);
                result.NewTrees.Add(newTree);
                report.TreesChanged++;
                report.Changed.Add(ps.RelPath + "\t" + Sha256(newTree.GetText().ToString()));
            }
            result.Output = errors.Count > 0 ? comp : output;
        }

        static string Sha256(string s)
        {
            using (var h = System.Security.Cryptography.SHA256.Create())
                return string.Concat(h.ComputeHash(Encoding.UTF8.GetBytes(s)).Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }

        // ---------------------------------------------------------------- the syntax rewriter
        sealed class Rewriter : CSharpSyntaxRewriter
        {
            readonly Pass p;
            public Rewriter(Pass p) : base(false) { this.p = p; }

            public override SyntaxList<TNode> VisitList<TNode>(SyntaxList<TNode> list)
            {
                var rewritten = base.VisitList(list);
                if (typeof(TNode) != typeof(MemberDeclarationSyntax)) return rewritten;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (!(list[i] is MethodDeclarationSyntax method) || !p.counters.TryGetValue(method, out var c) || c.TargetCount == 0)
                        continue;
                    var body = rewritten[i];
                    var trailing = body.GetTrailingTrivia();
                    // Keep generated entries on the closing-brace line so the original source line map is intact.
                    var entries = Enumerable.Range(1, c.TargetCount).Select(sub =>
                        (TNode)(SyntaxNode)CounterEntry(method, sub).WithTrailingTrivia(sub == c.TargetCount ? trailing : SyntaxTriviaList.Create(SyntaxFactory.Space)));
                    rewritten = rewritten.Replace(body, body.WithTrailingTrivia(SyntaxFactory.Space)).InsertRange(i + 1, entries);
                }
                return rewritten;
            }

            static MethodDeclarationSyntax CounterEntry(MethodDeclarationSyntax method, int sub)
            {
                // Keep the declaring type (Harmony keys __state by type) and all authored argument/alias attributes.
                var args = method.ParameterList.Parameters.Select(x =>
                    (x.Modifiers.Any(SyntaxKind.OutKeyword) ? "out " : x.Modifiers.Any(SyntaxKind.RefKeyword) ? "ref " :
                     x.Modifiers.Any(SyntaxKind.InKeyword) ? "in " : "") + x.Identifier.Text);
                string subText = sub.ToString(CultureInfo.InvariantCulture);
                string name = "__tcCounter_" + method.Identifier.ValueText + "_" + subText;
                string call = method.Identifier.Text + "(" + string.Join(", ", args.Append(subText)) + ")";
                var entry = method.WithIdentifier(SyntaxFactory.Identifier(name))
                    .WithBody(null).WithExpressionBody(SyntaxFactory.ArrowExpressionClause(SyntaxFactory.ParseExpression(call)))
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
                // No source trivia is needed on the generated member. In particular, retain directives only on the body.
                entry = entry.ReplaceTrivia(entry.DescendantTrivia(descendIntoTrivia: false), (_, _) => default);
                return entry.NormalizeWhitespace(eol: " ");
            }

            public override SyntaxNode VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                var u = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node);
                if (p.counters.TryGetValue(node, out var c)) u = ApplyCounter(u, c);
                return Jitp(node, u);
            }
            public override SyntaxNode VisitConstructorDeclaration(ConstructorDeclarationSyntax node) => Jitp(node, base.VisitConstructorDeclaration(node));
            public override SyntaxNode VisitDestructorDeclaration(DestructorDeclarationSyntax node) => Jitp(node, base.VisitDestructorDeclaration(node));
            public override SyntaxNode VisitOperatorDeclaration(OperatorDeclarationSyntax node) => Jitp(node, base.VisitOperatorDeclaration(node));
            public override SyntaxNode VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node) => Jitp(node, base.VisitConversionOperatorDeclaration(node));
            public override SyntaxNode VisitAccessorDeclaration(AccessorDeclarationSyntax node) => Jitp(node, base.VisitAccessorDeclaration(node));
            public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => Jitp(node, base.VisitLocalFunctionStatement(node));
            public override SyntaxNode VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
            {
                var u = base.VisitParenthesizedLambdaExpression(node);
                return p.jitp.TryGetValue(node, out var j) && j.Kind != JKind.Already ? Wrap(node, Apply(u, j)) : u;
            }

            public override SyntaxNode VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
            {
                var u = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node);
                if (!p.jitp.TryGetValue(node, out var j) || j.Kind == JKind.Already) return u;
                var prm = u.Parameter;
                var plist = SyntaxFactory.ParameterList(
                    SyntaxFactory.Token(prm.GetLeadingTrivia(), SyntaxKind.OpenParenToken, SyntaxTriviaList.Empty),
                    SyntaxFactory.SingletonSeparatedList(prm.WithoutTrivia()),
                    SyntaxFactory.Token(SyntaxTriviaList.Empty, SyntaxKind.CloseParenToken, prm.GetTrailingTrivia()));
                var pl = SyntaxFactory.ParenthesizedLambdaExpression(u.AttributeLists, u.Modifiers, null, plist, u.ArrowToken, u.Block, u.ExpressionBody);
                p.report.LambdasParenthesised++;
                return Wrap(node, Apply(pl, j));
            }

            /// <summary>Review round 3 (finding "rewritten text no longer re-parses when a lambda is the first element of a
            /// collection expression"): an attributed lambda that is a collection-expression element or an argument in
            /// brackets is wrapped in parentheses (`[[MethodImpl..] (x) => e]` reads as an attribute list); same IL, the
            /// trivia stays outside, no line break is added.</summary>
            static SyntaxNode Wrap(SyntaxNode original, SyntaxNode lambda)
            {
                // review round 4 (minor finding J2): also the value of an assignment inside an object or collection initializer
                // (`[1] = [attr] (x) => e` reads as a collection expression) and an element of an initializer
                bool inInitializer = original.Parent is InitializerExpressionSyntax ||
                                     (original.Parent is AssignmentExpressionSyntax asg && asg.Right == original && asg.Parent is InitializerExpressionSyntax);
                if (!inInitializer && !(original.Parent is ExpressionElementSyntax) && !(original.Parent is ArgumentSyntax a && a.Parent is BracketedArgumentListSyntax)) return lambda;
                var e = (ExpressionSyntax)lambda;
                return SyntaxFactory.ParenthesizedExpression(
                    SyntaxFactory.Token(e.GetLeadingTrivia(), SyntaxKind.OpenParenToken, SyntaxTriviaList.Empty),
                    e.WithoutLeadingTrivia().WithoutTrailingTrivia(),
                    SyntaxFactory.Token(SyntaxTriviaList.Empty, SyntaxKind.CloseParenToken, e.GetTrailingTrivia()));
            }

            public override SyntaxNode VisitPropertyDeclaration(PropertyDeclarationSyntax node)
            {
                var u = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node);
                if (!p.jitp.ContainsKey(node) || u.ExpressionBody == null) return u;
                p.report.PropertiesExpanded++;
                return u.WithExpressionBody(null).WithSemicolonToken(default).WithAccessorList(Getter(u.ExpressionBody, u.SemicolonToken));
            }

            public override SyntaxNode VisitIndexerDeclaration(IndexerDeclarationSyntax node)
            {
                var u = (IndexerDeclarationSyntax)base.VisitIndexerDeclaration(node);
                if (!p.jitp.ContainsKey(node) || u.ExpressionBody == null) return u;
                p.report.PropertiesExpanded++;
                return u.WithExpressionBody(null).WithSemicolonToken(default).WithAccessorList(Getter(u.ExpressionBody, u.SemicolonToken));
            }

            public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
            {
                var u = (InvocationExpressionSyntax)base.VisitInvocationExpression(node);
                if (!p.matchedSlots.TryGetValue(node, out var slot)) return u;
                var arg = SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(slot)));
                var args = u.ArgumentList.Arguments.Insert(0, arg);
                // M1 B7a (gap G3-P-4): Matched(first slot, n, __originalMethod) for a transpiler with a row per target
                if (p.matchedOriginal.Contains(node)) args = args.Add(SyntaxFactory.Argument(SyntaxFactory.IdentifierName("__originalMethod")));
                return u.WithArgumentList(u.ArgumentList.WithArguments(args));
            }

            SyntaxNode Jitp(SyntaxNode original, SyntaxNode updated) =>
                p.jitp.TryGetValue(original, out var j) && j.Kind != JKind.Already ? Apply(updated, j) : updated;

            static SyntaxNode Apply(SyntaxNode n, JAction j) => j.Kind == JKind.Merge ? Merge(n, j.List, j.Attr) : Insert(n);

            static AccessorListSyntax Getter(ArrowExpressionClauseSyntax eb, SyntaxToken semi)
            {
                var arrow = eb.ArrowToken;
                var getter = SyntaxFactory.AccessorDeclaration(SyntaxKind.GetAccessorDeclaration,
                    SyntaxFactory.SingletonList(NewList().WithTrailingTrivia(SyntaxFactory.Space)), SyntaxFactory.TokenList(),
                    SyntaxFactory.Token(SyntaxKind.GetKeyword).WithTrailingTrivia(SyntaxFactory.Space), null,
                    SyntaxFactory.ArrowExpressionClause(SyntaxFactory.Token(SyntaxTriviaList.Empty, SyntaxKind.EqualsGreaterThanToken, arrow.TrailingTrivia), eb.Expression),
                    SyntaxFactory.Token(semi.LeadingTrivia, SyntaxKind.SemicolonToken, SyntaxTriviaList.Create(SyntaxFactory.Space)));
                return SyntaxFactory.AccessorList(
                    SyntaxFactory.Token(arrow.LeadingTrivia, SyntaxKind.OpenBraceToken, SyntaxTriviaList.Create(SyntaxFactory.Space)),
                    SyntaxFactory.SingletonList(getter),
                    SyntaxFactory.Token(SyntaxTriviaList.Empty, SyntaxKind.CloseBraceToken, semi.TrailingTrivia));
            }

            static AttributeListSyntax NewList() =>
                SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(
                    SyntaxFactory.ParseName("global::System.Runtime.CompilerServices.MethodImpl"),
                    SyntaxFactory.ParseAttributeArgumentList("(" + Opts + ".NoInlining | " + Opts + ".NoOptimization)"))));

            static SyntaxList<AttributeListSyntax> ListsOf(SyntaxNode n) => n switch
            {
                BaseMethodDeclarationSyntax m => m.AttributeLists,
                AccessorDeclarationSyntax a => a.AttributeLists,
                LocalFunctionStatementSyntax l => l.AttributeLists,
                ParenthesizedLambdaExpressionSyntax pl => pl.AttributeLists,
                _ => throw new InvalidOperationException("no attribute lists on " + n.Kind()),
            };

            static SyntaxNode WithLists(SyntaxNode n, SyntaxList<AttributeListSyntax> lists) => n switch
            {
                BaseMethodDeclarationSyntax m => m.WithAttributeLists(lists),
                AccessorDeclarationSyntax a => a.WithAttributeLists(lists),
                LocalFunctionStatementSyntax l => l.WithAttributeLists(lists),
                ParenthesizedLambdaExpressionSyntax pl => pl.WithAttributeLists(lists),
                _ => throw new InvalidOperationException("no attribute lists on " + n.Kind()),
            };

            /// <summary>Adds the attribute list right before the first token after the existing lists, taking over that
            /// token's leading trivia, so the attribute sits on the declaration's own line.</summary>
            static SyntaxNode Insert(SyntaxNode n)
            {
                var lists = ListsOf(n);
                var first = lists.Count > 0 ? lists[lists.Count - 1].GetLastToken().GetNextToken() : n.GetFirstToken();
                var lead = first.LeadingTrivia;
                var n2 = n.ReplaceToken(first, first.WithLeadingTrivia(SyntaxTriviaList.Empty));
                var al = NewList().WithLeadingTrivia(lead).WithTrailingTrivia(SyntaxFactory.Space);
                return WithLists(n2, ListsOf(n2).Add(al));
            }

            static SyntaxNode Merge(SyntaxNode n, int li, int ai)
            {
                var lists = ListsOf(n);
                var al = lists[li];
                var a = al.Attributes[ai];
                AttributeSyntax a2;
                var args = a.ArgumentList?.Arguments ?? default(SeparatedSyntaxList<AttributeArgumentSyntax>);
                int pos = -1;
                for (int i = 0; i < args.Count; i++) if (args[i].NameEquals == null) { pos = i; break; }
                if (pos < 0)
                {
                    var arg = SyntaxFactory.AttributeArgument(SyntaxFactory.ParseExpression(Opts + ".NoInlining | " + Opts + ".NoOptimization"));
                    a2 = a.WithArgumentList(a.ArgumentList == null ? SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(arg)) : a.ArgumentList.WithArguments(args.Insert(0, arg)));
                }
                else
                {
                    var e = args[pos].Expression;
                    var merged = SyntaxFactory.ParseExpression("(" + Opts + ")(" + e.WithoutTrivia().ToFullString() + ") | " + Opts + ".NoInlining | " + Opts + ".NoOptimization").WithTriviaFrom(e);
                    a2 = a.WithArgumentList(a.ArgumentList.WithArguments(args.Replace(args[pos], args[pos].WithExpression(merged))));
                }
                return WithLists(n, lists.Replace(al, al.WithAttributes(al.Attributes.Replace(a, a2))));
            }

            static MethodDeclarationSyntax ApplyCounter(MethodDeclarationSyntax u, CounterAction c)
            {
                string s = c.Slot.ToString(CultureInfo.InvariantCulture);
                var stmt = SyntaxFactory.ParseStatement("global::TwinCells.Platform.PatchCounters.Hit(" + s + (c.TargetCount > 0 ? ", __tcCounterSub" : "") + ");")
                    .WithLeadingTrivia(SyntaxTriviaList.Empty).WithTrailingTrivia(SyntaxFactory.Space);
                if (c.TargetCount > 0)
                {
                    // Ordinary C# calls continue to use the direct sub-slot.
                    var prm = SyntaxFactory.ParseParameterList("(int __tcCounterSub = 0)").Parameters[0];
                    u = u.WithParameterList(u.ParameterList.WithParameters(u.ParameterList.Parameters.Add(prm)));
                }
                if (u.Body != null)
                {
                    // the counter goes on the open-brace line, taking over the brace's trailing trivia, so a directive
                    // (#if) that leads the first statement stays at the start of its line (review finding, M1 B1)
                    var open = u.Body.OpenBraceToken;
                    var counter = stmt.WithTrailingTrivia(open.TrailingTrivia.Count > 0 ? open.TrailingTrivia : SyntaxTriviaList.Create(SyntaxFactory.Space));
                    return u.WithBody(u.Body.WithOpenBraceToken(open.WithTrailingTrivia(SyntaxFactory.Space)).WithStatements(u.Body.Statements.Insert(0, counter)));
                }
                var arrow = u.ExpressionBody.ArrowToken;
                var expr = u.ExpressionBody.Expression;
                var semi = u.SemicolonToken;
                var end = SyntaxFactory.Token(SyntaxTriviaList.Empty, SyntaxKind.SemicolonToken, SyntaxTriviaList.Create(SyntaxFactory.Space));
                StatementSyntax tail;
                if (expr is ThrowExpressionSyntax te) tail = SyntaxFactory.ThrowStatement(default(SyntaxList<AttributeListSyntax>), te.ThrowKeyword, te.Expression, end);
                else if (c.ReturnsVoid) tail = SyntaxFactory.ExpressionStatement(default(SyntaxList<AttributeListSyntax>), expr, end);
                else tail = SyntaxFactory.ReturnStatement(default(SyntaxList<AttributeListSyntax>), SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(SyntaxFactory.Space), expr, end);
                var block = SyntaxFactory.Block(
                    SyntaxFactory.Token(arrow.LeadingTrivia, SyntaxKind.OpenBraceToken, arrow.TrailingTrivia.Count > 0 ? arrow.TrailingTrivia : SyntaxTriviaList.Create(SyntaxFactory.Space)),
                    SyntaxFactory.List(new[] { stmt, tail }),
                    SyntaxFactory.Token(semi.LeadingTrivia, SyntaxKind.CloseBraceToken, semi.TrailingTrivia));
                return u.WithExpressionBody(null).WithSemicolonToken(default).WithBody(block);
            }
        }

        // ---------------------------------------------------------------- names and helpers
        static bool IsHookHub(IMethodSymbol m) => m?.ContainingType != null && TypeKey(m.ContainingType.OriginalDefinition) == PartsPass.HookHubType;

        static bool InSource(ITypeSymbol t) => t != null && t.OriginalDefinition.DeclaringSyntaxReferences.Length > 0;

        bool InPart(ITypeSymbol t, PartSource ps)
        {
            var refs = t?.OriginalDefinition.DeclaringSyntaxReferences ?? default;
            return t != null && refs.Length > 0 && refs.All(r => partOf.TryGetValue(r.SyntaxTree, out var p) && p.Folder == ps.Folder);
        }

        /// <summary>ILTool-style type name: Namespace.Type/Nested with metadata arity; constructed generics add &lt;args&gt;.</summary>
        internal static string TypeKey(ITypeSymbol t)
        {
            switch (t)
            {
                case null: return "?";
                case IArrayTypeSymbol a: return TypeKey(a.ElementType) + "[" + new string(',', a.Rank - 1) + "]";
                case IPointerTypeSymbol p: return TypeKey(p.PointedAtType) + "*";
                case ITypeParameterSymbol tp: return (tp.TypeParameterKind == TypeParameterKind.Method ? "!!" : "!") + tp.Ordinal.ToString(CultureInfo.InvariantCulture);
                case INamedTypeSymbol n:
                    {
                        var def = n.OriginalDefinition;
                        string head = def.ContainingType != null
                            ? TypeKey(def.ContainingType) + "/" + def.MetadataName
                            : (def.ContainingNamespace == null || def.ContainingNamespace.IsGlobalNamespace ? "" : def.ContainingNamespace.ToDisplayString() + ".") + def.MetadataName;
                        if (!SymbolEqualityComparer.Default.Equals(n, def) && !n.IsUnboundGenericType)
                        {
                            var args = new List<ITypeSymbol>();
                            for (var x = n; x != null; x = x.ContainingType) args.InsertRange(0, x.TypeArguments);
                            if (args.Count > 0) head += "<" + string.Join(",", args.Select(TypeKey)) + ">";
                        }
                        return head;
                    }
                case IDynamicTypeSymbol _: return "dynamic";
            }
            return t.ToDisplayString();
        }

        static string Params(IMethodSymbol m) => string.Join(",", m.Parameters.Select(p => TypeKey(p.Type) + (p.RefKind == RefKind.None ? "" : "&")));

        internal static string MethodKey(IMethodSymbol m) => m == null ? "?" : TypeKey(m.ContainingType.OriginalDefinition) + "::" + m.Name;

        string MemberKey(SyntaxNode n)
        {
            var sym = Model(n.SyntaxTree).GetEnclosingSymbol(n.SpanStart);
            while (sym is IMethodSymbol m && (m.MethodKind == MethodKind.AnonymousFunction || m.MethodKind == MethodKind.LocalFunction)) sym = sym.ContainingSymbol;
            if (sym == null) return "?";
            return (sym.ContainingType == null ? "" : TypeKey(sym.ContainingType.OriginalDefinition) + "::") + sym.Name;
        }

        static string Describe(ISymbol s) => s is IMethodSymbol m && (m.MethodKind == MethodKind.AnonymousFunction || m.MethodKind == MethodKind.LocalFunction)
            ? (m.MethodKind == MethodKind.LocalFunction ? "local function " + m.Name : "a lambda")
            : (s.ContainingType == null ? s.Name : TypeKey(s.ContainingType.OriginalDefinition) + "::" + s.Name);

        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s.Substring(1);

        static string Short(SyntaxNode n)
        {
            var s = n == null ? "" : string.Join(" ", n.ToString().Split(new[] { '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries));
            return s.Length > 80 ? s.Substring(0, 77) + "..." : s;
        }

        string Loc(SyntaxNode n)
        {
            if (n == null) return "?";
            var line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            return (partOf.TryGetValue(n.SyntaxTree, out var p) ? p.RelPath : n.SyntaxTree.FilePath) + ":" + line.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>One error per location line and message (review round 3: the guarded-symbol scan meets the same name
        /// more than once on a line).</summary>
        void Error(SyntaxNode n, string message) { var e = Loc(n) + ": " + message; if (errorSeen.Add(e)) errors.Add(e); }
    }
}
