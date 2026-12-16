// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Unit tests of build/gates/ILParity.cs (gate G-PARITY, M1 B1b) on hand-made IL samples in ILTool's text form.
// tests/offline/Run-OfflineTests.ps1 compiles this file with TestKit.cs and ILParity.cs and runs every Test* method.
// Each plumbing class has at least one positive sample (the class explains the hunk) and one negative sample (a nearby
// change it must not explain); further tests cover the normalisation, the alignment checks (branches, exception
// regions), the hunk merge, the metadata rules and the gate level (signature map, DROP, MANUAL, allowlist, parts=0).
// Sample lines: "op operand" with offsets = instruction indices; "@k" is a branch target index k; exception rows are
// written as ILTool prints them ("eh Finally try=<start>+<length> h=<start>+<length>"), in indices.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TwinCells.Gates;

namespace TwinCells.Tests.Offline
{
    public static class ILParityTests
    {
        // ---------------------------------------------------------------- helpers
        const string Hex64 = "2BF9B6F4E587ED63F701613C589FBC2162CB083B729009619A6BA3B233D3BF47";
        const string Hit1 = "call TwinCells.Platform.PatchCounters::Hit|Void(Int32)";
        const string Hit2 = "call TwinCells.Platform.PatchCounters::Hit|Void(Int32,Int32)";
        const string Matched = "call TwinCells.Platform.HookHub::Matched|Void(Int32,Int32)";
        const string TypeOf = "call System.Type::GetTypeFromHandle|System.Type(System.RuntimeTypeHandle)";
        const string Log = "call PartLog::Info|Void(String)";

        static List<string> Raw(string[] lines)
        {
            var raw = new List<string>();
            int i = 0;
            foreach (var l in lines)
            {
                if (l.StartsWith("eh ", StringComparison.Ordinal)) { raw.Add(l); continue; }
                var t = Regex.Replace(l, @"@(\d+)", m => "IL_" + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture).ToString("x4", CultureInfo.InvariantCulture));
                raw.Add("IL_" + i.ToString("x4", CultureInfo.InvariantCulture) + ": " + t);
                i++;
            }
            return raw;
        }

        static IlMethod MK(string key, string meta, params string[] lines)
        {
            var m = IlMethod.Create(key);
            IlParse.Body(m, Raw(lines), new IlNorm(null));
            m.Meta = meta ?? "";
            return m;
        }
        static IlMethod M(params string[] lines) => MK("Part::Do|Void()", "", lines);

        // ---------------------------------------------------------------- the reviewed lists (M1 B1 review round 3)
        // Every sample is classified with the repository's build/gates/parity-rules.tsv and build/hookhub-api.tsv; a test
        // that needs a row the repository does not have yet (the GATE member map arrives with B2) adds it to a copy.
        static string[] ruleLines, hubLines;
        static ParityRules real;
        static void LoadLists()
        {
            if (ruleLines != null) return;
            var root = TestContext.Current.Need("RepoRoot");
            ruleLines = System.IO.File.ReadAllLines(System.IO.Path.Combine(root, "build", "gates", "parity-rules.tsv"));
            hubLines = System.IO.File.ReadAllLines(System.IO.Path.Combine(root, "build", "hookhub-api.tsv"));
        }
        static ParityRules RealRules()
        {
            if (real != null) return real;
            LoadLists();
            var r = ParityRules.Parse(ruleLines, hubLines);
            if (r.Errors.Count > 0) throw new TestFailure("the repository's lists do not parse: " + string.Join(" | ", r.Errors));
            return real = r;
        }
        /// <summary>The repository's rules plus extra rows (rule, value, extra, source).</summary>
        static ParityRules RulesWith(params string[] extraRows)
        {
            LoadLists();
            var r = ParityRules.Parse(ruleLines.Concat(extraRows), hubLines);
            if (r.Errors.Count > 0) throw new TestFailure("extra rows do not parse: " + string.Join(" | ", r.Errors));
            return r;
        }
        /// <summary>The build's type-origin.tsv the samples assume (REFL's typed member must be another part's).</summary>
        static readonly Dictionary<string, string> SampleOrigins = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CoopSyncFixes"] = "parts/19-SyncFixes", ["CoopShrineFix"] = "parts/17-Shrine", ["Part"] = "parts/02-DeadCamera", ["PartWork"] = "parts/02-DeadCamera",
            ["CoopPadFix"] = "parts/27-Pad", ["CoopFrameFix"] = "parts/07-Frame", ["PlayerTint"] = "parts/07-Frame",
        };
        /// <summary>R-opt parts.tsv inverted (Alpha2 part name -> NN) for the samples.</summary>
        static readonly Dictionary<string, int> SamplePartNumbers = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["CoopSyncFixes"] = 19, ["CoopShrineFix"] = 17, ["CoopFrameFix"] = 7, ["CoopDeadCameraFix"] = 2, ["CoopPadFix"] = 27, ["CoopLobby"] = 10,
        };
        static ClassContext Ctx(ClassContext c = null)
        {
            c = c ?? new ClassContext();
            if (c.Rules == null) c.Rules = RealRules();
            if (c.COrigins == null) c.COrigins = SampleOrigins;
            if (c.RTypeOrigins == null) c.RTypeOrigins = SampleOrigins;
            if (c.PartNumbers == null) c.PartNumbers = SamplePartNumbers;
            return c;
        }
        /// <summary>Review round 4: the counted methods of patch-methods.tsv (COUNTER), the reported transpilers of
        /// transpilers.tsv (REPORT) for a sample.</summary>
        static ClassContext Counted(params string[] keys) { var c = new ClassContext(); foreach (var k in keys) c.CountedKeys.Add(k); return c; }
        static ClassContext MultiCounted(string key) { var c = Counted(key.Split('|')[0]); c.MultiTargetKeys.Add(key); return c; }
        static ClassContext Reported(params string[] keys) { var c = new ClassContext(); foreach (var k in keys) c.ReportedTranspilers.Add(k); return c; }
        const string FindType2 = "call CoopPackRuntime.PackParts::FindType|System.Type(String,String)";
        // stand-in GATE rows for the generic samples (PartGate::Allow, a FaultGate constructor with an Int32 policy constant):
        // B2c's map names exact members with their signatures, and the repository has no PartGate member rows (the pack
        // runtime's gate); the real map is tested by the B2c samples below without this context
        static ClassContext GateCtx(ClassContext c = null)
        {
            c = c ?? new ClassContext();
            c.Rules = RulesWith("gate-member\tCoopPackRuntime.PartGate::Allow|Boolean()\tTwinCells.Platform.FaultGate::Allow|Boolean()\ttest: member map stand-in",
                                "gate-member\tCoopPackRuntime.PartGate::.ctor|Void(Int32)\tTwinCells.Platform.FaultGate::.ctor|Void(Int32)\ttest: member map stand-in");
            return Ctx(c);
        }

        static List<Hunk> Diff(IlMethod r, IlMethod c, ClassContext ctx = null, string mapping = null)
        {
            ParityGate.CompareMethod(r, c, mapping, Ctx(ctx), out var hunks, out _);
            return hunks;
        }
        static string Classes(List<Hunk> hunks) => string.Join(",", hunks.Select(h => h.Class ?? "null"));
        static void Explained(string expected, IlMethod r, IlMethod c, ClassContext ctx = null)
        {
            var h = Diff(r, c, ctx);
            TestContext.True(h.Count > 0, "a difference expected");
            var why = string.Join(" | ", h.Where(x => x.Class == null).Select(x => x.Why));
            TestContext.Equal(expected, Classes(h), "classes (" + why + ")");
        }
        static void Unexplained(IlMethod r, IlMethod c, ClassContext ctx = null)
        {
            var h = Diff(r, c, ctx);
            TestContext.True(h.Any(x => x.Class == null), "an unexplained hunk expected, got " + Classes(h));
        }

        // A tail shared by both sides, so that hunks sit inside a method body.
        static readonly string[] Tail = { "ldarg.0", "call PartWork::Run|Void(Part)", "ret" };
        static string[] With(params string[] head) => head.Concat(Tail).ToArray();

        // ---------------------------------------------------------------- PIN
        // a stack-valid pin check (B1 fix: the removed condition must test a value the class owns, found by the stack flow)
        static IlMethod PinR() => M(With("ldsfld Part::PinPath:String", "call CoopPackRuntime.PackPins::Sha256|String(String)", "ldstr \"" + Hex64 + "\"",
            "call System.String::op_Inequality|Boolean(String,String)", "brfalse.s @8", "ldstr \"GameProxy pin mismatch\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw"));

        public static void TestPinPositive(TestContext t)
        {
            Explained("PIN", PinR(), M(Tail));
            // an added jump to the first instruction after the hunk ("skip the removed check") is PIN too
            Explained("PIN", PinR(), M("br.s @1", "ldarg.0", "call PartWork::Run|Void(Part)", "ret"));
        }

        public static void TestPinNegativeRemovedCondition(TestContext t) =>
            Unexplained(M(With("ldsfld Part::_enabled:Boolean", "brfalse.s @4", "ldc.i4.1", "pop")), M(Tail));

        public static void TestPinNegativeAddsCode(TestContext t) =>
            Unexplained(M(With("ldstr \"" + Hex64 + "\"", "call CoopPackRuntime.PackPins::Sha256|String(String)", "pop")),
                        M(With("ldc.i4.1", "stsfld Part::_ok:Boolean")));

        // ---------------------------------------------------------------- PROXYV
        public static void TestProxyvPositive(TestContext t) => Explained("PROXYV",
            M(With("call DeadCameraProxyFingerprint::Verify|Boolean()", "brtrue.s @3", "ret")), M(Tail));

        public static void TestProxyvNegative(TestContext t) =>
            Unexplained(M(With("call DeadCameraProxyFingerprint::Verify|Boolean()", "pop")), M(With("call PartWork::Other|Void()")));

        // ---------------------------------------------------------------- FIND
        // (review round 4: the SRC form PackParts.FindType(part, type), pack/PackParts.cs:68, and its find-pair row; review
        // round 5: FindType -> typeof drops the presence check and is unexplained, R5-FIND-1 / f1; the design's "typed +
        // Present" form `ModuleHost.Present(19) ? typeof(CoopSyncFixes) : null` is the conversion, R5-FIND-1c / f1c)
        const string HostPresent = "call TwinCells.Platform.ModuleHost::Present|Boolean(TwinCells.Platform.ModuleId)";
        public static void TestFindPositive(TestContext t)
        {
            var r = M(With("ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stloc.0"));
            Explained("FIND", r, M(With("ldc.i4.s 19", HostPresent, "brtrue.s @5", "ldnull", "br.s @7", "ldtoken CoopSyncFixes", TypeOf, "stloc.0")), P(7));
            Explained("FIND", r, M(With("ldc.i4.s 19", HostPresent, "brfalse.s @6", "ldtoken CoopSyncFixes", TypeOf, "br.s @7", "ldnull", "stloc.0")), P(7));
            Unexplained(r, M(With("ldtoken CoopSyncFixes", TypeOf, "stloc.0")), P(7));                                                                   // R5-FIND-1
            Unexplained(r, M(With("ldc.i4.s 19", HostPresent, "brtrue.s @6", "ldtoken CoopSyncFixes", TypeOf, "br.s @7", "ldnull", "stloc.0")), P(7));     // inverted: typeof when absent
            Unexplained(r, M(With("ldc.i4.7", HostPresent, "brtrue.s @5", "ldnull", "br.s @7", "ldtoken CoopSyncFixes", TypeOf, "stloc.0")), P(10));        // the module of another part
            Unexplained(r, M(With("ldc.i4.s 19", HostPresent, "brtrue.s @5", "ldnull", "br.s @7", "ldtoken CoopShrineFix", TypeOf, "stloc.0")), P(7));     // another type
            Unexplained(r, M(With("ldc.i4.s 19", HostPresent, "brfalse.s @6", "ldtoken CoopSyncFixes", TypeOf, "stloc.0")), P(7));                        // guard-statement form (fail closed)
        }

        public static void TestFindNegativeOtherType(TestContext t) =>
            Unexplained(M(With("ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stloc.0")),
                        M(With("ldtoken CoopShrineFix", TypeOf, "stloc.0")));

        // ---------------------------------------------------------------- REFL
        static IlMethod ReflR() => M(With("ldtoken CoopSyncFixes", TypeOf, "ldstr \"DeadOnClient\"", "ldc.i4.s 40",
            "callvirt System.Type::GetField|System.Reflection.FieldInfo(String,System.Reflection.BindingFlags)", "ldnull",
            "callvirt System.Reflection.FieldInfo::GetValue|Object(Object)", "castclass System.Collections.Generic.HashSet`1<Int32>", "stloc.0"));

        public static void TestReflPositive(TestContext t) => Explained("REFL", ReflR(),
            M(With("ldsfld CoopSyncFixes::DeadOnClient:System.Collections.Generic.HashSet`1<Int32>", "stloc.0")));

        public static void TestReflNegativeOtherMember(TestContext t) => Unexplained(ReflR(),
            M(With("ldsfld CoopSyncFixes::AliveOnClient:System.Collections.Generic.HashSet`1<Int32>", "stloc.0")));

        // ---------------------------------------------------------------- TARGET
        static IlMethod TargetR() => M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60",
            "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)", "stloc.0"));

        public static void TestTargetPositive(TestContext t) => Explained("TARGET", TargetR(),
            M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "call System.Array::Empty|!!0[]()`1<System.Type>",
                   "call TwinCells.Platform.HookHub::Method|System.Reflection.MethodBase(System.Type,String,System.Type[])", "stloc.0")));

        public static void TestTargetNegativeOtherName(TestContext t) => Unexplained(TargetR(),
            M(With("ldtoken NetNode", TypeOf, "ldstr \"SendLine\"", "call System.Array::Empty|!!0[]()`1<System.Type>",
                   "call TwinCells.Platform.HookHub::Method|System.Reflection.MethodBase(System.Type,String,System.Type[])", "stloc.0")));

        // ---------------------------------------------------------------- HOOK
        const string HarmonyPatch = "callvirt HarmonyLib.Harmony::Patch|System.Reflection.MethodInfo(System.Reflection.MethodBase,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod)";
        const string HubPatch = "call TwinCells.Platform.HookHub::Patch|Void(TwinCells.Platform.ModuleId,HarmonyLib.Harmony,System.Reflection.MethodBase,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod)";

        // the ModuleId constant is the first argument, six instructions before the call: it takes the call's class
        public static void TestHookPositive(TestContext t) => Explained("HOOK,HOOK",
            M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop")),
            M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)));

        public static void TestHookNegative(TestContext t) => Unexplained(
            M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop")),
            M(With("call PartWork::InstallEverything|Void()")));

        // ---------------------------------------------------------------- GATE
        // (review round 3: the member map is a gate-member row; the repository has none before B2, GateCtx adds two)
        public static void TestGatePositive(TestContext t) => Explained("GATE",
            M(With("ldsfld Part::_gate:CoopPackRuntime.PartGate", "callvirt CoopPackRuntime.PartGate::Allow|Boolean()", "brfalse.s @5")),
            M(With("ldsfld Part::_gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::Allow|Boolean()", "brfalse.s @5")), GateCtx());

        public static void TestGateNegative(TestContext t)
        {
            Unexplained(
                M(With("ldsfld Part::_gate:CoopPackRuntime.PartGate", "callvirt CoopPackRuntime.PartGate::Allow|Boolean()", "brfalse.s @5")),
                M(With("ldsfld Part::_gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::Allow|Boolean()", "call System.Console::WriteLine|Void()", "brfalse.s @6")), GateCtx());
            // without the member map row (the repository's lists before B2) a gate member call is not GATE
            Unexplained(
                M(With("ldsfld Part::_gate:CoopPackRuntime.PartGate", "callvirt CoopPackRuntime.PartGate::Allow|Boolean()", "brfalse.s @5")),
                M(With("ldsfld Part::_gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::Allow|Boolean()", "brfalse.s @5")));
        }

        // ---------------------------------------------------------------- ENTRY
        const string RCtorMeta = "flags=Public, HideBySig, SpecialName, RTSpecialName;impl=IL;sig=20:Void(ModCore.Mods.ModInfo);params=[1:info:None];attrs=[System.Runtime.CompilerServices.NullableContextAttribute::.ctor|Void(Byte)(Byte:1)];maxstack=8;initlocals=False";
        const string CCtorMeta = "flags=Public, HideBySig, SpecialName, RTSpecialName;impl=IL;sig=20:Void();params=[];attrs=[];maxstack=8;initlocals=False";

        public static void TestEntryPositive(TestContext t)
        {
            Explained("ENTRY", MK("CoopFlintFix::.ctor|Void(ModCore.Mods.ModInfo)", RCtorMeta, "ldarg.0", "ldarg.1", "call ModCore.Mods.ModBase::.ctor|Void(ModCore.Mods.ModInfo)", "ret"),
                               MK("CoopFlintFix::.ctor|Void()", CCtorMeta, "ldarg.0", "call System.Object::.ctor|Void()", "ret"));
            TestContext.Equal("ENTRY", IlClassify.ClassifyMeta(RCtorMeta, CCtorMeta, "ENTRY", out _), "constructor metadata");
            TestContext.Equal("ENTRY", IlClassify.ClassifyTypeMeta("flags=Public, Sealed, BeforeFieldInit;base=ModCore.Mods.ModBase;ifaces=[];attrs=[]",
                "flags=Public, Sealed, BeforeFieldInit;base=System.Object;ifaces=[];attrs=[]", RealRules()), "type metadata");
        }

        public static void TestEntryNegative(TestContext t)
        {
            Unexplained(M("ldarg.0", "ldarg.1", "call ModCore.Mods.ModBase::.ctor|Void(ModCore.Mods.ModInfo)", "ret"),
                        M("ldarg.0", "call System.Object::.ctor|Void()", "ldc.i4.1", "stsfld CoopFlintFix::Armed:Boolean", "ret"));
            TestContext.True(IlClassify.ClassifyTypeMeta("flags=Public, Sealed;base=ModCore.Mods.ModBase;ifaces=[];attrs=[]",
                "flags=Public;base=System.Object;ifaces=[];attrs=[]", RealRules()) == null, "a flags change besides the base type is not ENTRY");
            // review round 3: the base is the entry-base row (ModCore.Mods.ModBase), not any type named *.ModBase
            TestContext.True(IlClassify.ClassifyTypeMeta("flags=Public;base=Evil.ModBase;ifaces=[];attrs=[]",
                "flags=Public;base=System.Object;ifaces=[];attrs=[]", RealRules()) == null, "another *.ModBase is not ENTRY");
        }

        // ---------------------------------------------------------------- NAME (with the hunk merge around GetTypeFromHandle)
        // (review round 4: the exact name-string rows of SRC; CoopFlintFix.cs:44)
        static IlMethod NameR() => M(With("ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()",
            "ldstr \"DeadCellsMultiplayerMod.Ghost.KingWeaponSupport\"", "callvirt System.Reflection.Assembly::GetType|System.Type(String)", "stloc.0"));

        public static void TestNamePositive(TestContext t)
        {
            Explained("NAME", NameR(), M(With("ldtoken DeadCellsMultiplayerMod.Ghost.KingWeaponSupport", TypeOf, "stloc.0")));
            // a DeadCellsMultiplayerMod.* string that SRC does not have is no NAME row (review round 4: no prefix)
            Unexplained(M(With("ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()",
                    "ldstr \"DeadCellsMultiplayerMod.Foo\"", "callvirt System.Reflection.Assembly::GetType|System.Type(String)", "stloc.0")),
                M(With("ldtoken DeadCellsMultiplayerMod.Foo", TypeOf, "stloc.0")));
        }

        public static void TestNameNegative(TestContext t) => Unexplained(NameR(),
            M(With("ldtoken DeadCellsMultiplayerMod.LobbySession", TypeOf, "stloc.0")));

        // ---------------------------------------------------------------- BREADCRUMB
        public static void TestBreadcrumbPositive(TestContext t)
        {
            Explained("BREADCRUMB", M(Tail), M(With("ldstr \"p2.select.enter\"", "call TwinCells.Diagnostics.LastStep::Enter|Void(String)")));
            // try/finally with the exit mark: the added finally region and the leave are breadcrumb plumbing
            Explained("BREADCRUMB,BREADCRUMB,BREADCRUMB",
                M("ldarg.0", "call PartWork::Run|Void(Part)", "ret"),
                M("ldstr \"p1.after.enter\"", "call TwinCells.Diagnostics.LastStep::Enter|Void(String)", "ldarg.0", "call PartWork::Run|Void(Part)",
                  "leave.s @8", "ldstr \"p1.after.exit\"", "call TwinCells.Diagnostics.LastStep::Exit|Void(String)", "endfinally", "ret",
                  "eh Finally try=2+3 h=5+3"));
        }

        public static void TestBreadcrumbNegative(TestContext t)
        {
            Unexplained(M(Tail), M(With("ldstr \"hello\"", "call TwinCells.Diagnostics.LastStep::Enter|Void(String)")));
            Unexplained(M(Tail), M(With("ldstr \"p2.select.enter\"", Log)));
        }

        // ---------------------------------------------------------------- COUNTER
        public static void TestCounterPositive(TestContext t)
        {
            // (review round 4: a counter only at the entry of a counted method of patch-methods.tsv)
            Explained("COUNTER", M(Tail), M(With("ldc.i4.s 12", Hit1)), Counted("Part::Do"));
            const string Prefix = "Part::Pre|Void(Part,Int32)";
            Explained("COUNTER", MK(Prefix, "", Tail),
                                 MK(Prefix, "", With("ldc.i4.3", "ldarg.1", Hit2)), MultiCounted(Prefix));
            const string Dispose = "CoopBossTargetPatch::BeforeDisposeSlot|Void(Int32,Int32)";
            var ctx = MultiCounted(Dispose);
            Explained("COUNTER", M("ldarg.0", "call " + Dispose, "ret"), M("ldarg.0", "ldc.i4.0", "call " + Dispose, "ret"), ctx);
            Unexplained(M("ldarg.0", "call " + Dispose, "ret"), M("ldarg.0", "ldc.i4.1", "call " + Dispose, "ret"), ctx);
        }

        public static void TestCounterNegative(TestContext t)
        {
            Unexplained(M(Tail), M("ldarg.0", "ldc.i4.s 12", Hit1, "call PartWork::Run|Void(Part)", "ret"));   // not at entry
            Unexplained(M("ldarg.0", "call PartWork::Take|Void(Part,Object)", "ret"), M("ldarg.0", "ldnull", "call PartWork::Take|Void(Part,Object)", "ret"));
            Unexplained(MK("Part::Pre|Void(Part)", "", Tail), MK("Part::Pre|Void(Part)", "", With("ldc.i4.3", "ldarg.1", Hit2)));
        }

        // M1 B9a (gate false reject first met in parts 16 and 17, ShrineLateDeathPatch.BeforePendingDeath and ShrineReplicaPatch.
        // ObserveAttached): a counted method whose parameters a lambda captures starts with the compiler's closure prologue, and
        // the parts pass's counter (the first statement) follows it; anything else before the counter stays unexplained
        public static void TestB9aCounterAfterClosurePrologue(TestContext t)
        {
            const string NewDc = "newobj Part/<>c__DisplayClass5_0::.ctor|Void()";
            string[] Pro(params string[] stores) => new[] { NewDc, "stloc.0" }.Concat(stores).ToArray();
            string[] Store(string arg, string field) => new[] { "ldloc.0", arg, "stfld Part/<>c__DisplayClass5_0::" + field };
            string[] Both(string[] pro, params string[] counter) => pro.Concat(counter).Concat(Tail).ToArray();
            var one = Pro(Store("ldarg.0", "mob:dc.en.Mob"));
            var three = Pro(Store("ldarg.0", "level:dc.pr.Level").Concat(Store("ldarg.1", "source:dc.level.Mob")).Concat(Store("ldarg.2", "actor:dc.en.Mob")).ToArray());
            Explained("COUNTER", M(Both(one)), M(Both(one, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            Explained("COUNTER", M(Both(three)), M(Both(three, "ldc.i4.s 82", Hit1)), Counted("Part::Do"));
            // the display class kept on the stack (used once): newobj, then dup, ldarg, stfld per captured parameter
            var onStack = new[] { NewDc, "dup", "ldarg.0", "stfld Part/<>c__DisplayClass5_0::mob:dc.en.Mob", "dup", "ldarg.1", "stfld Part/<>c__DisplayClass5_0::n:Int32" };
            Explained("COUNTER", M(Both(onStack)), M(Both(onStack, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            var stackTwice = new[] { NewDc, "dup", "ldarg.0", "stfld Part/<>c__DisplayClass5_0::a:dc.en.Mob", "dup", "ldarg.0", "stfld Part/<>c__DisplayClass5_0::b:dc.en.Mob" };
            Unexplained(M(Both(stackTwice)), M(Both(stackTwice, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            // another type's display class, a stored value that is no parameter, a parameter stored twice, a field of another class,
            // the address of the local, and one more instruction after the prologue: not at method entry
            var otherType = new[] { "newobj Other/<>c__DisplayClass5_0::.ctor|Void()", "stloc.0", "ldloc.0", "ldarg.0", "stfld Other/<>c__DisplayClass5_0::mob:dc.en.Mob" };
            Unexplained(M(Both(otherType)), M(Both(otherType, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            var notArg = Pro(Store("ldc.i4.1", "flag:Boolean"));
            Unexplained(M(Both(notArg)), M(Both(notArg, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            var twice = Pro(Store("ldarg.0", "a:dc.en.Mob").Concat(Store("ldarg.0", "b:dc.en.Mob")).ToArray());
            Unexplained(M(Both(twice)), M(Both(twice, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            var otherField = Pro("ldloc.0", "ldarg.0", "stfld Part::Cache:dc.en.Mob");
            Unexplained(M(Both(otherField)), M(Both(otherField, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            var address = new[] { NewDc, "stloc.0", "ldloca.s 0", "ldarg.0", "stfld Part/<>c__DisplayClass5_0::mob:dc.en.Mob" };
            Unexplained(M(Both(address)), M(Both(address, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            var extra = one.Concat(new[] { "ldarg.0", "pop" }).ToArray();
            Unexplained(M(Both(extra)), M(Both(extra, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
        }

        // M1 B10a (gate false reject first met in part 19, CoopSyncFixes.ReadConnectionId: a local function that captures a
        // parameter): the compiler keeps the display class as a struct in a local, so the prologue is (ldloca L; ldarg n;
        // stfld DC::f)+ with no newobj; anything else before the counter stays unexplained
        public static void TestB10aCounterAfterStructClosurePrologue(TestContext t)
        {
            string[] S(string arg, string field, string loc = "ldloca.s 0", string dc = "Part/<>c__DisplayClass7_0") => new[] { loc, arg, "stfld " + dc + "::" + field };
            string[] Both(string[] pro, params string[] counter) => pro.Concat(counter).Concat(Tail).ToArray();
            void Yes(string[] pro) => Explained("COUNTER", M(Both(pro)), M(Both(pro, "ldc.i4.s 74", Hit1)), Counted("Part::Do"));
            int n = 0;
            void No(string[] pro) { n++; try { Unexplained(M(Both(pro)), M(Both(pro, "ldc.i4.s 74", Hit1)), Counted("Part::Do")); } catch (TestFailure e) { throw new TestFailure("negative " + n + ": " + e.Message); } }
            Yes(S("ldarg.0", "__instance:NetNode"));
            Yes(S("ldarg.0", "net:NetNode").Concat(S("ldarg.1", "line:String")).ToArray());
            // another local, a parameter stored twice, a stored value that is no parameter, the parameter's address, two display
            // structs, another type's struct, a struct nested one level deeper, a field of the type itself, one more instruction
            No(S("ldarg.0", "a:NetNode").Concat(S("ldarg.1", "b:String", "ldloca.s 1")).ToArray());
            No(S("ldarg.0", "a:NetNode").Concat(S("ldarg.0", "b:NetNode")).ToArray());
            No(S("ldc.i4.1", "flag:Boolean"));
            No(S("ldarga.s 0", "a:NetNode"));
            No(S("ldarg.0", "a:NetNode").Concat(S("ldarg.1", "b:String", "ldloca.s 0", "Part/<>c__DisplayClass7_1")).ToArray());  // (IlNorm keeps the _n of a display class, not its ordinal)
            No(S("ldarg.0", "a:NetNode", "ldloca.s 0", "Other/<>c__DisplayClass7_0"));
            No(S("ldarg.0", "a:NetNode", "ldloca.s 0", "Part/<>c__DisplayClass7_0/Inner"));
            No(new[] { "ldloca.s 0", "ldarg.0", "stfld Part::Cache:NetNode" });
            No(S("ldarg.0", "a:NetNode").Concat(new[] { "ldarg.0", "pop" }).ToArray());
        }

        // M1 B10a (gate false reject first met in part 19: SRC looks its targets up on a static run-time Type field, such as
        // CoopSyncFixes.Mobs = Type.GetType("...MobsSynchronization"), where the port names typeof(MS)): a TARGET binding of
        // parity-sigmap.tsv (ClassContext.TargetTypes: field -> type) lets the R lookup's receiver ldsfld of that field count
        // as that type's token; without a binding, or with another bound type, the receiver stays a computed type
        public static void TestB10aTargetBoundTypeField(TestContext t)
        {
            const string Field = "Part::Mobs:System.Type";
            var r = M(With("ldsfld " + Field, "ldstr \"Hook_Mob_onDie\"", "ldc.i4.s 60", GetMethodBF, "stloc.0"));
            IlMethod C(string type, string name) => M(With("ldtoken " + type, TypeOf, "ldstr \"" + name + "\"", Empty, HubMethod, "stloc.0"));
            ClassContext Bound(string type) { var c = new ClassContext(); c.TargetTypes[Field] = type; return c; }
            Explained("TARGET,TARGET", r, C("MobsSync", "Hook_Mob_onDie"), Bound("MobsSync"));  // two hunks: the receiver, then the lookup call
            Unexplained(r, C("MobsSync", "Hook_Mob_onDie"));                                   // no binding: a computed type
            Unexplained(r, C("MobsSync", "Hook_Mob_onDie"), Bound("NetNode"));                 // the field is bound to another type
            Unexplained(r, C("MobsSync", "Hook_Mob_onAttack"), Bound("MobsSync"));             // another name
            var other = M(With("ldsfld Part::Lobby:System.Type", "ldstr \"Hook_Mob_onDie\"", "ldc.i4.s 60", GetMethodBF, "stloc.0"));
            Unexplained(other, C("MobsSync", "Hook_Mob_onDie"), Bound("MobsSync"));            // a field without a binding
        }

        // ---------------------------------------------------------------- REPORT
        // M1 B3a (gap G-B3-2): the count is a local the matching writes (here from a call), no longer another object's field
        public static void TestReportPositive(TestContext t) => Explained("REPORT",
            M(Find, "stloc.2", "ldloc.0", "ldloc.1", "ret"), M(Find, "stloc.2", "ldloc.0", "ldc.i4.s 4", "ldloc.2", Matched, "ldloc.1", "ret"), Reported("Part::Do"));
        const string Find = "call PartWork::Find|Int32()";
        const string FindAll = "call PartWork::FindAll|Int32[]()";

        // M1 B3a (gap G-B3-2; findings R5-REPORT-1/2, R6/R7 q3 and q4): the count is exactly the matching's own count
        public static void TestReportCountIsTheMatchingsOwnCount(TestContext t)
        {
            var rFound = M(FindAll, "stloc.2", "ldloc.0", "ldloc.1", "ret");
            string[] C(params string[] count) => new[] { FindAll, "stloc.2", "ldloc.0", "ldc.i4.s 4" }.Concat(count).Concat(new[] { Matched, "ldloc.1", "ret" }).ToArray();
            Explained("REPORT", rFound, M(C("ldloc.2", "ldlen", "conv.i4")), Reported("Part::Do"));                                   // found.Length
            Unexplained(rFound, M(C("ldloc.2", "ldlen", "conv.i4", "ldloc.2", "ldlen", "conv.i4", "sub", "ldc.i4.1", "add")), Reported("Part::Do")); // q3
            Unexplained(rFound, M(FindAll, "stloc.2", "ldloc.0", "ldc.i4.s 4", "ldloc.2", "ldlen", "brtrue.s @9", "ldc.i4.0", "br.s @10", "ldc.i4.1", Matched, "ldloc.1", "ret"), Reported("Part::Do")); // q4
            Unexplained(rFound, M(C("ldsfld Part::ExpectedSites:Int32")), Reported("Part::Do"));                                       // R5-REPORT-2
            Unexplained(rFound, M(C("ldloc.2", "ldfld Counter::Sites:Int32")), Reported("Part::Do"));                                   // another object's field
            Unexplained(rFound, M(C("ldloc.2", "callvirt System.String::get_Length|Int32()")), Reported("Part::Do"));                   // no report-count row
            // a counter local: `int n = 0; ... n++;` -> Matched(n); `n - n + 1` is no count (R5-REPORT-1); a flag set to 1 is none
            string[] Inc = { "ldc.i4.0", "stloc.2", "ldloc.2", "ldc.i4.1", "add", "stloc.2" };
            var rInc = M(Inc.Concat(new[] { "ldloc.0", "ldloc.1", "ret" }).ToArray());
            Explained("REPORT", rInc, M(Inc.Concat(new[] { "ldloc.0", "ldc.i4.s 4", "ldloc.2", Matched, "ldloc.1", "ret" }).ToArray()), Reported("Part::Do"));
            Unexplained(rInc, M(Inc.Concat(new[] { "ldloc.0", "ldc.i4.s 4", "ldloc.2", "ldloc.2", "sub", "ldc.i4.1", "add", Matched, "ldloc.1", "ret" }).ToArray()), Reported("Part::Do"));
            string[] Flag = { "ldc.i4.0", "stloc.2", "ldc.i4.1", "stloc.2" };
            Unexplained(M(Flag.Concat(new[] { "ldloc.0", "ldloc.1", "ret" }).ToArray()), M(Flag.Concat(new[] { "ldloc.0", "ldc.i4.s 4", "ldloc.2", Matched, "ldloc.1", "ret" }).ToArray()), Reported("Part::Do"));
            // an iterator transpiler (CSF's RewriteRemoteDoorCalls): the hoisted local of its own state machine, in MoveNext,
            // reported for the iterator method Part::Tr
            const string F = "Part/<Tr>d__#::<replaced>5__2:Int32";
            string[] Hoist = { "ldarg.0", "ldarg.0", "ldfld " + F, "ldc.i4.1", "add", "stfld " + F };
            var rIt = MK("Part/<Tr>d__#::MoveNext|Boolean()", "", Hoist.Concat(new[] { "ldc.i4.0", "ret" }).ToArray());
            Explained("REPORT", rIt, MK("Part/<Tr>d__#::MoveNext|Boolean()", "", Hoist.Concat(new[] { "ldc.i4.s 4", "ldarg.0", "ldfld " + F, Matched, "ldc.i4.0", "ret" }).ToArray()), Reported("Part::Tr"));
            Unexplained(rIt, MK("Part/<Tr>d__#::MoveNext|Boolean()", "", Hoist.Concat(new[] { "ldc.i4.s 4", "ldarg.0", "ldfld " + F, Matched, "ldc.i4.0", "ret" }).ToArray()), Reported("Part::Other"));
            Unexplained(rIt, MK("Part/<Tr>d__#::MoveNext|Boolean()", "", Hoist.Concat(new[] { "ldc.i4.s 4", "ldarg.0", "ldfld Other/<Tr>d__#::<replaced>5__2:Int32", Matched, "ldc.i4.0", "ret" }).ToArray()), Reported("Part::Tr"));
            TestContext.Equal("Part::Tr", IlClassify.ReportOwnerKey(IlMethod.Create("Part/<Tr>d__#::MoveNext|Boolean()")), "the iterator's transpiler key");
            TestContext.Equal("Part::MoveNext", IlClassify.ReportOwnerKey(IlMethod.Create("Part::MoveNext|Boolean()")), "an ordinary MoveNext");
        }

        public static void TestReportNegative(TestContext t)
        {
            Unexplained(M("ldloc.0", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "ldloc.2", Log, "ldloc.1", "ret"));
            Unexplained(M("ldloc.0", "stloc.3", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "ldloc.2", Matched, "ldloc.1", "ret"));
        }

        // M1 B7a (gap G3-P-4): a reported transpiler with a build/transpilers.tsv row per target (part 23's
        // DownedLevelTestTranspiler) reports Matched(first slot, n, __originalMethod); the third argument is the transpiler's
        // own trailing MethodBase parameter, and the three-argument form is explained exactly for such a transpiler
        const string Matched3 = "call TwinCells.Platform.HookHub::Matched|Void(Int32,Int32,System.Reflection.MethodBase)";
        public static void TestReportWithOriginalMethod(TestContext t)
        {
            const string Key = "Part::Do|Void(Int32,System.Reflection.MethodBase)";
            IlMethod R() => MK(Key, "", Find, "stloc.2", "ldloc.0", "ldloc.1", "ret");
            IlMethod C(params string[] tail) => MK(Key, "", new[] { Find, "stloc.2", "ldloc.0", "ldc.i4.s 4", "ldloc.2" }.Concat(tail).Concat(new[] { "ldloc.1", "ret" }).ToArray());
            ClassContext Multi() { var c = Reported("Part::Do"); c.ReportedMultiTranspilers.Add("Part::Do"); return c; }
            Explained("REPORT", R(), C("ldarg.1", Matched3), Multi());                                                       // __originalMethod (argument 1 of a static method)
            Unexplained(R(), C("ldarg.1", Matched3), Reported("Part::Do"));                                                  // three arguments, one row
            Unexplained(R(), C(Matched), Multi());                                                                           // two arguments, a row per target
            Unexplained(R(), C("ldarg.0", Matched3), Multi());                                                               // another parameter
            Unexplained(R(), C("ldnull", Matched3), Multi());                                                                // no target at all
            Unexplained(R(), C("ldsfld Part::Original:System.Reflection.MethodBase", Matched3), Multi());                    // a field, not the parameter
            const string KeyObj = "Part::Do|Void(Int32,Object)";
            Unexplained(MK(KeyObj, "", Find, "stloc.2", "ldloc.0", "ldloc.1", "ret"),
                        MK(KeyObj, "", Find, "stloc.2", "ldloc.0", "ldc.i4.s 4", "ldloc.2", "ldarg.1", Matched3, "ldloc.1", "ret"), Multi()); // the last parameter is no MethodBase
            TestContext.True(IlParse.IsMatchedCall(Matched3) && IlParse.IsMatchedCall(Matched) && !IlParse.IsMatchedCall(Log), "both report forms are Matched calls");
        }

        // M1 B7a (round-8 finding R8-3): a compiler-made local-function name has a pipe of its own; the signature is read
        // after the last pipe before the parameter list (parts 23 and 24 install through a local function `Patch`)
        public static void TestLocalFunctionSignature(TestContext t)
        {
            const string Local = "call ComboFixPatch::<Install>g__Patch|9_0|Void(System.Reflection.MethodBase,String,String,String,Int32)";
            TestContext.True(IlParse.ReturnsVoid(Local), "a local function returning void");
            TestContext.Equal(5, IlParse.ParamCount(Local), "its five parameters");
            TestContext.Equal("System.Reflection.MethodBase,String,String,String,Int32", string.Join(",", IlParse.ParamTypes(Local)), "its parameter types");
            const string LocalInt = "call CoopBranchVisibilityPatch::<Install>g__Count|12_1|Int32(String)";
            TestContext.True(!IlParse.ReturnsVoid(LocalInt), "a local function returning Int32");
            TestContext.Equal(1, IlParse.ParamCount(LocalInt), "one parameter");
            TestContext.True(IlParse.ReturnsVoid("call PartWork::Run|Void(Part)") && IlParse.ParamCount("call PartWork::Run|Void(Part)") == 1, "an ordinary method as before");
        }

        // ---------------------------------------------------------------- JITP and the derived metadata rule
        const string MetaR = "flags=Private, Static, HideBySig;impl=IL;sig=00:Void();params=[];attrs=[];maxstack=2;initlocals=True;locals=[Int32]";
        // review round 6 (blocker "JITP never explains the attribute the parts pass adds"): ILTool prints
        // MethodImplAttributes.ToString(), and the enum has no [Flags]: NoInlining|NoOptimization (0x48) prints "72"
        const string MetaJ = "flags=Private, Static, HideBySig;impl=72;sig=00:Void();params=[];attrs=[];maxstack=2;initlocals=True;locals=[Int32]";

        public static void TestJitpPositive(TestContext t)
        {
            TestContext.Equal("JITP", IlClassify.ClassifyMeta(MetaR, MetaJ, null, out _), "impl flags (ILTool's form 72)");
            var h = Diff(MK("P::A|Void()", MetaR, Tail), MK("P::A|Void()", MetaJ, Tail));
            TestContext.Equal(0, h.Count, "no body hunk");
            // an existing [MethodImpl(NoInlining)] (R "NoInlining") merges to 72; a name list is decoded too
            TestContext.Equal("JITP", IlClassify.ClassifyMeta(MetaR.Replace("impl=IL", "impl=NoInlining"), MetaJ, null, out _), "NoInlining -> 72");
            TestContext.Equal("JITP", IlClassify.ClassifyMeta(MetaR, MetaR.Replace("impl=IL", "impl=NoInlining, NoOptimization"), null, out _), "a name list");
            TestContext.Equal("JITP", IlClassify.ClassifyMeta(MetaR.Replace("impl=IL", "impl=AggressiveInlining"), MetaR.Replace("impl=IL", "impl=328"), null, out _), "an existing AggressiveInlining kept, the JITP bits added");
            TestContext.Equal(72, IlClassify.ImplBits("72") ?? -1, "ImplBits(72)");
            TestContext.Equal(0, IlClassify.ImplBits("IL") ?? -1, "ImplBits(IL)");
        }

        public static void TestJitpNegative(TestContext t)
        {
            TestContext.True(IlClassify.ClassifyMeta(MetaR, MetaR.Replace("impl=IL", "impl=AggressiveInlining"), null, out _) == null, "AggressiveInlining is not JITP");
            TestContext.True(IlClassify.ClassifyMeta(MetaR, MetaJ.Replace("flags=Private", "flags=Public"), null, out _) == null, "a flags change is not JITP");
            // review round 6: exactly the R bits plus NoInlining|NoOptimization
            TestContext.True(IlClassify.ClassifyMeta(MetaR, MetaR.Replace("impl=IL", "impl=328"), null, out _) == null, "AggressiveInlining added with the JITP bits is not JITP");
            TestContext.True(IlClassify.ClassifyMeta(MetaR, MetaR.Replace("impl=IL", "impl=NoInlining"), null, out _) == null, "NoInlining alone is not JITP");
            TestContext.True(IlClassify.ClassifyMeta(MetaR.Replace("impl=IL", "impl=Synchronized"), MetaJ, null, out _) == null, "a dropped bit is not JITP");
            TestContext.True(IlClassify.ClassifyMeta(MetaR, MetaR.Replace("impl=IL", "impl=Bogus"), null, out _) == null, "an unknown impl name is not JITP");
        }

        public static void TestDerivedNeedsExplainedBody(TestContext t)
        {
            // review round 3: a maxstack change goes with an explained body; an added local only as a breadcrumb carrier
            var deeper = MetaJ.Replace("maxstack=2", "maxstack=3");
            var ok = ParityGate.CompareMethod(MK("P::A|Void()", MetaR, Tail), MK("P::A|Void()", deeper, With("ldc.i4.s 9", Hit1)), null, Ctx(Counted("P::A")), out _, out var mc);
            TestContext.Equal("explained", ok, "explained body + derived metadata");
            TestContext.Equal("JITP+DERIVED", mc, "metadata classes");
            var bad = ParityGate.CompareMethod(MK("P::A|Void()", MetaR, Tail), MK("P::A|Void()", deeper, Tail), null, Ctx(), out _, out _);
            TestContext.Equal("unexplained", bad, "derived metadata without a body change");
        }

        // ---------------------------------------------------------------- CTX
        // (review round 3: the SRC shape, CoopPadFix.cs:37 `DataRoot(Info)`; the AppContext/Path form is no listed CTX member)
        // (review round 4: the context field is the part's own: CoopPadFix in part 27)
        public static void TestCtxPositive(TestContext t) => Explained("CTX",
            M(With("ldarg.0", "callvirt ModCore.Mods.ModBase::get_Info|ModCore.Mods.ModInfo()", "call CoopPadFix::DataRoot|String(ModCore.Mods.ModInfo)", "stloc.0")),
            M(With("ldsfld CoopPadFix::Context:TwinCells.Platform.ModuleContext", "callvirt TwinCells.Platform.ModuleContext::get_DataRoot|String()", "stloc.0")), new ClassContext { ModuleIdValue = 27 });

        public static void TestCtxNegative(TestContext t) => Unexplained(
            M(With("call System.AppContext::get_BaseDirectory|String()", "ldstr \"coremod/data/CoopPadFix\"", "call System.IO.Path::Combine|String(String,String)", "stloc.0")),
            M(With("call System.AppContext::get_BaseDirectory|String()", "ldstr \"other\"", "call System.IO.Path::Combine|String(String,String)", "stloc.0")));

        // ---------------------------------------------------------------- ILREAD
        public static void TestIlreadPositive(TestContext t) => Explained("ILREAD",
            M(With("ldloc.0", "callvirt System.Reflection.MethodBase::GetMethodBody|System.Reflection.MethodBody()", "callvirt System.Reflection.MethodBody::GetILAsByteArray|Byte[]()", "stloc.1")),
            M(With("ldloc.0", "call TwinCells.Platform.IlBytes::Get|Byte[](System.Reflection.MethodBase)", "stloc.1")));

        public static void TestIlreadNegative(TestContext t) => Unexplained(
            M(With("ldloc.0", "callvirt System.Reflection.MethodBase::GetMethodBody|System.Reflection.MethodBody()", "callvirt System.Reflection.MethodBody::GetILAsByteArray|Byte[]()", "stloc.1")),
            M(With("ldloc.0", "call PartWork::Bytes|Byte[](System.Reflection.MethodBase)", "stloc.1")));

        // ---------------------------------------------------------------- PINMOVE
        // (review round 3: the constant's pinmove-const row names the literal's first 8 hex digits)
        const string HarmonyHex = "70E7647876B6C3D874EA99B56627A95D1DCE2E1DD791981A002578A2FEBC9BBD";
        public static void TestPinmovePositive(TestContext t)
        {
            Explained("PINMOVE", M(With("ldstr \"" + HarmonyHex + "\"", "stloc.0")), M(With("ldsfld TwinCells.Startup.EnvironmentPins::Harmony70E76478:String", "stloc.0")));
            Unexplained(M(With("ldstr \"" + Hex64 + "\"", "stloc.0")), M(With("ldsfld TwinCells.Startup.EnvironmentPins::Harmony70E76478:String", "stloc.0")));
            Unexplained(M(With("ldstr \"" + HarmonyHex + "\"", "stloc.0")), M(With("ldsfld TwinCells.Startup.EnvironmentPins::Evil70E76478:String", "stloc.0")));
        }

        public static void TestPinmoveNegative(TestContext t) => Unexplained(
            M(With("ldstr \"CoopLoadFix\"", "stloc.0")), M(With("ldsfld TwinCells.Startup.EnvironmentPins::Harmony70E76478:String", "stloc.0")));

        // ---------------------------------------------------------------- HELPER
        const string OldPatch = "call CoopSyncFixes::Patch|Void(HarmonyLib.Harmony,System.Type,String,String)";
        const string NewPatch = "call CoopSyncFixes::Patch|Void(TwinCells.Platform.ModuleId,System.Type,String,String)";
        static IlMethod HelperR() => M(With("ldarg.0", "ldsfld CoopSyncFixes::Mobs:System.Type", "ldstr \"Hook_Mob_onDie\"", "ldstr \"BeforeMobDie\"", NewPatch));
        static IlMethod HelperC() => M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldstr \"BeforeMobDie\"", NewPatch));

        public static void TestHelperPositive(TestContext t)
        {
            // R's call operand was rewritten to the new signature by the sigmap (operand map), so the call lines match
            var ctx = HelperCtx(); ctx.HelperKeys.Add(OldPatch.Substring(5));
            Explained("HELPER", HelperR(), HelperC(), ctx);
        }
        // the parity-sigmap.tsv HELPER rows: the new signature, and the type the run-time Type field Mobs held
        static ClassContext HelperCtx()
        {
            var ctx = new ClassContext(); ctx.HelperKeys.Add(NewPatch.Substring(5));
            ctx.HelperTypes["CoopSyncFixes::Mobs:System.Type"] = "MobsSynchronization";
            return ctx;
        }

        public static void TestHelperNegative(TestContext t)
        {
            Unexplained(HelperR(), HelperC());   // no sigmap row: not a helper call site
            var ctx = new ClassContext(); ctx.HelperKeys.Add(NewPatch.Substring(5));
            Unexplained(M(With("ldarg.0", "ldsfld CoopSyncFixes::Mobs:System.Type", "ldstr \"Hook_Mob_onDie\"", "ldstr \"BeforeMobDie\"", NewPatch)),
                        M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldstr \"AfterMobDie\"", NewPatch)), ctx);
        }

        // ---------------------------------------------------------------- TRANSITIONAL (needs the hunk merge)
        static IlMethod TransR() => M(With("ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stloc.0"));
        static IlMethod TransC() => M(With("ldc.i4.s 19", "ldstr \"CoopSyncFixes\"", "call TwinCells.Platform.ModuleHost::TypeIfPresent|System.Type(TwinCells.Platform.ModuleId,String)", "stloc.0"));

        // the lookup call is TRANSITIONAL; the part name that the ModuleId constant replaces (split off by the LCS around
        // the shared type-name string) is an argument hunk of that pair (review round 4: the SRC form FindType(part, type))
        public static void TestTransitionalPositive(TestContext t) => Explained("TRANSITIONAL,TRANSITIONAL", TransR(), TransC());

        public static void TestTransitionalNegativeAtM1Exit(TestContext t) => Unexplained(TransR(), TransC(), new ClassContext { M1Exit = true });

        // ---------------------------------------------------------------- pairs (adjacent install statements)
        public static void TestTargetPlusHookPair(TestContext t)
        {
            // two adjacent statements the LCS keeps in one hunk: the lookup and the patch call
            Explained("TARGET+HOOK",
                M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String)",
                       "callvirt HarmonyLib.Harmony::Patch|System.Reflection.MethodInfo(System.Reflection.MethodBase)", "pop")),
                M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "call System.Array::Empty|!!0[]()`1<System.Type>",
                       "call TwinCells.Platform.HookHub::Method|System.Reflection.MethodBase(System.Type,String,System.Type[])", "call TwinCells.Platform.HookHub::Patch|Void(HarmonyLib.Harmony,System.Reflection.MethodBase)")));
            // separate statements: each hunk gets its own class; the ModuleId constant takes the class of its call
            Explained("TARGET,HOOK,HOOK",
                M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)",
                       "stloc.0", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop")),
                M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "call System.Array::Empty|!!0[]()`1<System.Type>",
                       "call TwinCells.Platform.HookHub::Method|System.Reflection.MethodBase(System.Type,String,System.Type[])",
                       "stloc.0", "ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)));
        }

        public static void TestModuleIdConstantMustMatchThePart(TestContext t) => Unexplained(
            M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop")),
            M(With("ldc.i4.3", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)),
            new ClassContext { ModuleIdValue = 2 });

        // M1 B2c (gap G-B2-2): a ModuleId that is not the first parameter of a static platform call (a later parameter, an
        // instance member, a constructor) has no row that gives it a meaning before B3: it fails closed, its own id too;
        // the first-parameter form keeps its rules (the own id of a HookHub install passes)
        public static void TestModuleIdOtherPositionsFailClosed(TestContext t)
        {
            foreach (var added in new[] {
                new[] { "ldstr \"x\"", "ldc.i4.2", "call TwinCells.Platform.ModuleHost::Note|Void(String,TwinCells.Platform.ModuleId)" },
                new[] { "ldsfld Part::_ctx:TwinCells.Platform.ModuleContext", "ldc.i4.2", "callvirt TwinCells.Platform.ModuleContext::Use|Void(TwinCells.Platform.ModuleId)" },
                new[] { "ldc.i4.2", "newobj TwinCells.Platform.ModuleLease::.ctor|Void(TwinCells.Platform.ModuleId)", "pop" } })
            {
                var ctx = new ClassContext { ModuleIdValue = 2 };
                var h = Diff(M(Tail), M(With(added)), ctx);
                var w = h.Count == 1 ? IlClassify.ModuleIdArguments(h[0], ctx) : "hunks=" + h.Count;
                TestContext.True(w != null && w.Contains("takes a ModuleId (parameter") && w.Contains("no row of hookhub-api.tsv or parity-rules.tsv gives a meaning"), added[added.Length - 1] + ": " + w);
            }
            var own = new ClassContext { ModuleIdValue = 2 };
            var hp = Diff(M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop")),
                          M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)), own);
            TestContext.True(hp.All(x => IlClassify.ModuleIdArguments(x, own) == null), "the own id of a HookHub install passes");
        }

        public static void TestConstantNextToPlumbingStaysUnexplained(TestContext t)
        {
            var h = Diff(M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)", "stloc.0", "ldc.i4.5", "stloc.1")),
                         M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "call System.Array::Empty|!!0[]()`1<System.Type>",
                                "call TwinCells.Platform.HookHub::Method|System.Reflection.MethodBase(System.Type,String,System.Type[])", "stloc.0", "ldc.i4.6", "stloc.1")));
            TestContext.Equal("TARGET,null", Classes(h), "the TARGET hunk does not absorb the changed constant");
        }

        public static void TestLocalRenumberingIsNotADifference(TestContext t)
        {
            // the removed pin check used local 0; the others shift down by one in C
            Explained("PIN", M("ldstr \"" + Hex64 + "\"", "call CoopPackRuntime.PackPins::Sha256|String(String)", "stloc.0", "ldloc.1", "call A::B|Void(Object)", "ldloc.s 2", "call A::C|Void(Object)", "ret"),
                             M("ldloc.0", "call A::B|Void(Object)", "ldloc.1", "call A::C|Void(Object)", "ret"));
            TestContext.Equal(0, Diff(M("ldloc.0", "call A::B|Void(Object)", "ldloc.1", "call A::C|Void(Object)", "ret"),
                                      M("ldloc.1", "call A::B|Void(Object)", "ldloc.0", "call A::C|Void(Object)", "ret")).Count, "a consistent renaming");
            var h = Diff(M("ldloc.0", "call A::B|Void(Object)", "ldloc.0", "call A::C|Void(Object)", "ret"),
                         M("ldloc.0", "call A::B|Void(Object)", "ldloc.1", "call A::C|Void(Object)", "ret"));
            TestContext.True(h.Count == 1 && h[0].Kind == "locals" && h[0].Class == null, "an inconsistent use: " + string.Join(";", h.Select(x => x.Kind + ":" + x.Class)));
        }

        public static void TestNeutralOnlyHunkIsUnexplained(TestContext t)
        {
            Unexplained(M(With("ldc.i4.5", "stloc.0")), M(With("ldc.i4.6", "stloc.0")));     // a changed constant
            Unexplained(M(With("ldloc.0", "brfalse.s @3")), M(Tail));                     // a removed condition
        }

        // ---------------------------------------------------------------- alignment checks
        public static void TestBranchRetargetIsUnexplained(TestContext t)
        {
            var r = M("ldloc.0", "brtrue.s @4", "ldc.i4.1", "stloc.1", "ldc.i4.2", "stloc.2", "ret");
            var c = M("ldloc.0", "brtrue.s @2", "ldc.i4.1", "stloc.1", "ldc.i4.2", "stloc.2", "ret");
            var h = Diff(r, c);
            // M1 B9b (gap G3-B9-1): a pair of conditional branches that target different places is left unmatched (IlDiff), so
            // the retarget is one body hunk of the two branches, which no class explains (before B9b: a "branch" hunk)
            TestContext.True(h.Count == 1 && h[0].Kind == "body" && h[0].Class == null && h[0].Removed.Count == 1 && h[0].Added.Count == 1 &&
                             h[0].Removed[0].Op == "brtrue.s" && h[0].Added[0].Op == "brtrue.s", "conditional branch target change: " + string.Join(";", h.Select(x => x.Kind + ":" + x.Class)));
            // an unconditional branch whose target moved keeps the "branch" hunk
            var ru = M("ldloc.0", "pop", "br.s @7", "ldc.i4.1", "stloc.1", "ldc.i4.2", "stloc.2", "ret");
            var cu = M("ldloc.0", "pop", "br.s @3", "ldc.i4.1", "stloc.1", "ldc.i4.2", "stloc.2", "ret");
            var hu = Diff(ru, cu);
            TestContext.True(hu.Count == 1 && hu[0].Kind == "branch" && hu[0].Class == null, "unconditional branch target change: " + string.Join(";", hu.Select(x => x.Kind + ":" + x.Class)));
        }

        public static void TestInsertedCounterKeepsBranchesAligned(TestContext t)
        {
            var r = M("ldloc.0", "brtrue.s @3", "call A::B|Void()", "ret");
            var c = M("ldc.i4.7", Hit1, "ldloc.0", "brtrue.s @5", "call A::B|Void()", "ret");
            TestContext.Equal("COUNTER", Classes(Diff(r, c, Counted("Part::Do"))), "classes");
        }

        public static void TestRemovedCatchRegionNeedsItsClass(TestContext t)
        {
            // a try/catch around a removed pin check goes with the PIN hunk
            Explained("PIN,PIN",
                M("ldstr \"" + Hex64 + "\"", "call CoopPackRuntime.PackPins::Sha256|String(String)", "pop", "leave.s @6", "pop", "leave.s @6", "ret",
                  "eh Catch try=0+4 h=4+2 System.Exception"),
                M("ret"));
            // an added catch region is no plumbing class
            Unexplained(M("call A::B|Void()", "ret"), M("call A::B|Void()", "leave.s @4", "pop", "leave.s @4", "ret", "eh Catch try=0+2 h=2+2 System.Exception"));
        }

        // ---------------------------------------------------------------- normalisation
        public static void TestNormalisation(TestContext t)
        {
            TestContext.Equal("X/<>c__DisplayClass#_2::<Run>b__#_1|Void()", IlNorm.Name("X/<>c__DisplayClass17_2::<Run>b__17_1|Void()"), "ordinals as G-IL");
            TestContext.Equal("<>f__AnonymousType#`2", IlNorm.Name("<>f__AnonymousType3`2"), "anonymous type numbers");
            var n = new IlNorm(null);
            TestContext.Equal("NetNode::_clients:Int32", n.Operand("NetNode::_clients|:Int32"), "field reference form");
            var rvaA = new Dictionary<string, string> { ["<PrivateImplementationDetails>::AAA:<PrivateImplementationDetails>/__StaticArrayInitTypeSize=20"] = "20:2BF9B6F4E587ED63" };
            var rvaB = new Dictionary<string, string> { ["<PrivateImplementationDetails>::BBB:<PrivateImplementationDetails>/__StaticArrayInitTypeSize=20"] = "20:2BF9B6F4E587ED63" };
            TestContext.Equal(new IlNorm(rvaA).Operand("<PrivateImplementationDetails>::AAA:<PrivateImplementationDetails>/__StaticArrayInitTypeSize=20"),
                              new IlNorm(rvaB).Operand("<PrivateImplementationDetails>::BBB:<PrivateImplementationDetails>/__StaticArrayInitTypeSize=20"), "array data by hash");
        }

        public static void TestSlotPlaceholder(TestContext t)
        {
            var a = M(With("ldc.i4.s 12", Hit1)); var b = M(With("ldc.i4.s 99", Hit1));
            TestContext.Equal(a.Content(), b.Content(), "Hit slot");
            var c = M("ldloc.0", "ldc.i4.3", "ldloc.1", "callvirt System.Collections.Generic.List`1<Int32>::get_Count|Int32()", Matched, "ret");
            var d = M("ldloc.0", "ldc.i4.8", "ldloc.1", "callvirt System.Collections.Generic.List`1<Int32>::get_Count|Int32()", Matched, "ret");
            TestContext.Equal(c.Content(), d.Content(), "Matched slot through the argument expression");
            TestContext.Equal("ldc.i4 <slot>", c.Body[1].Text, "placeholder");
            var e = M("ldloc.0", "ldc.i4.3", "stloc.2", "ret"); var f = M("ldloc.0", "ldc.i4.8", "stloc.2", "ret");
            TestContext.True(e.Content() != f.Content(), "other constants stay");
        }

        // ---------------------------------------------------------------- gate level
        sealed class Dump
        {
            public List<string> Types = new List<string>(), Methods = new List<string>(), Il = new List<string>(), Meta = new List<string>();
            public Dump T(string name, string meta) { Types.Add(name + "\tPublic\t0\t0"); Meta.Add("T\t" + name + "\t" + meta); return this; }
            public Dump F(string key, string meta) { var c = key.IndexOf("::", StringComparison.Ordinal); Methods.Add("F\t" + key.Substring(0, c) + "\t" + key.Substring(c + 2) + "\tPrivate\t-\t-"); Meta.Add("F\t" + key + "\t" + meta); return this; }
            public Dump Mt(string key, string meta, params string[] lines)
            {
                Il.Add("== " + key + "  il=" + lines.Length + " hash=0"); foreach (var l in Raw(lines)) Il.Add("   " + l);
                Meta.Add("M\t" + key + "\t" + meta); return this;
            }
            public IlSide Side() => IlSide.Read(Types, Methods, Il, Meta);
        }
        const string TMeta = "flags=Public, BeforeFieldInit;base=System.Object;ifaces=[];attrs=[]";
        const string MMeta = "flags=Public, Static, HideBySig;impl=IL;sig=00:Void();params=[];attrs=[];maxstack=8;initlocals=False";
        static ParityInput Input(Dump r, Dump c, params string[] partTypes)
        {
            var origins = partTypes.Select(x => x + "\tparts/02-DeadCamera").ToArray();
            LoadLists();
            return new ParityInput
            {
                R = r.Side(), C = c.Side(), ROrigins = origins, COrigins = origins,
                RTypeFiles = partTypes.Select(x => x + "\tparts/02-DeadCamera/" + x + ".cs").ToArray(),
                PartNames = new[] { "02-DeadCamera\tCoopDeadCameraFix" },
                RulesLines = ruleLines, HookHubApiLines = hubLines,
            };
        }

        public static void TestGateNoPartsPasses(TestContext t)
        {
            LoadLists();
            var res = ParityGate.Run(new ParityInput { R = new Dump().T("CoopPack", TMeta).Side(), C = new Dump().Side(), ROrigins = new[] { "CoopPack\tpack" }, RulesLines = ruleLines, HookHubApiLines = hubLines });
            TestContext.Equal("G-PARITY: PASS parts=0 unexplained=0 allowlist=0 unused=0", res.Verdict, "verdict");
            // review round 3: without the reviewed lists the gate fails, even with no part
            var none = ParityGate.Run(new ParityInput { R = new Dump().T("CoopPack", TMeta).Side(), C = new Dump().Side(), ROrigins = new[] { "CoopPack\tpack" } });
            TestContext.True(!none.Pass && none.Errors.Any(e => e.Contains("parity-rules.tsv or build/hookhub-api.tsv is empty or missing")), "no lists: " + none.Verdict);
            var bad = ParityGate.Run(new ParityInput { R = new Dump().T("CoopPack", TMeta).Side(), C = new Dump().Side(), ROrigins = new[] { "CoopPack\tpack" },
                RulesLines = ruleLines.Concat(new[] { "pin-member\tEvil::Hash\t-\t-" }).ToArray(), HookHubApiLines = hubLines.Concat(new[] { "Add\tinstall-native\tsomewhere" }).ToArray() });
            TestContext.True(!bad.Pass && bad.Errors.Any(e => e.Contains("names its source")) && bad.Errors.Any(e => e.Contains("HookHub.Add is not a install-native member")), "malformed rows: " + string.Join(" | ", bad.Errors));
        }

        public static void TestGateDropAndAllowlist(TestContext t)
        {
            var r = new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Run|Void()", MMeta, "ret").T("DeadCameraProxyFingerprint", TMeta).Mt("DeadCameraProxyFingerprint::Verify|Boolean()", MMeta, "ldc.i4.1", "ret");
            var c = new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Run|Void()", MMeta, "ret");
            var input = Input(r, c, "DeadCameraPatch", "DeadCameraProxyFingerprint");
            var res = ParityGate.Run(input);
            TestContext.True(!res.Pass && res.Unexplained == 1, "a removed type without a row fails: " + res.Verdict);
            var refHash = Regex.Match(string.Join("\n", res.Report), @"UNEXPLAINED type-removed\tDeadCameraProxyFingerprint\t-\t([0-9A-F]{16})").Groups[1].Value;
            TestContext.True(refHash.Length == 16, "report names the R hash");
            input.AllowlistLines = new[] { "type-removed\tDeadCameraProxyFingerprint\t-\t" + refHash + "\tPROXYV+DROP\t02" };
            input.OrderLines = new[] { "1\t02-DeadCamera\tDeadCameraProxyFingerprint.cs\t" + Hex64 + "\tdeleted" };
            res = ParityGate.Run(input);
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=1 unused=0", res.Verdict, "DROP with the deleted file");
            input.OrderLines = new[] { "1\t02-DeadCamera\tDeadCameraProxyFingerprint.cs\t" + Hex64 + "\tedited" };
            res = ParityGate.Run(input);
            TestContext.True(!res.Pass && res.Report.Any(l => l.Contains("DROP: parts/02-DeadCamera/DeadCameraProxyFingerprint.cs not 'deleted'")), "DROP without the deleted file: " + res.Verdict);
            input.OrderLines = new[] { "1\t02-DeadCamera\tDeadCameraProxyFingerprint.cs\t" + Hex64 + "\tdeleted" };
            input.AllowlistLines = new[] { "type-removed\tDeadCameraProxyFingerprint\t-\t0000000000000000\tPROXYV+DROP\t02" };
            TestContext.True(!ParityGate.Run(input).Pass, "a wrong refHash fails");
            input.AllowlistLines = new[] { "type-removed\tDeadCameraProxyFingerprint\t-\t" + refHash + "\tPROXYV+DROP\t02", "type-removed\tGhost\t-\t-\tDROP\t02" };
            res = ParityGate.Run(input);
            TestContext.True(!res.Pass && res.Unused == 1, "an unused row fails: " + res.Verdict);
        }

        public static void TestGateManualRow(TestContext t)
        {
            var r = new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Run|Void()", MMeta, "ldc.i4.5", "pop", "ret");
            var c = new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Run|Void()", MMeta, "ldc.i4.6", "pop", "ret");
            var input = Input(r, c, "DeadCameraPatch");
            var res = ParityGate.Run(input);
            TestContext.True(!res.Pass && res.Unexplained == 1, "a changed constant fails: " + res.Verdict);
            var m = Regex.Match(string.Join("\n", res.Report), @"UNEXPLAINED method-changed\tDeadCameraPatch::Run\|Void\(\)\t([0-9A-F]{16})\t([0-9A-F]{16})");
            var row = "method-changed\tDeadCameraPatch::Run|Void()\t" + m.Groups[1].Value + "\t" + m.Groups[2].Value + "\tMANUAL\t02";
            input.AllowlistLines = new[] { row };
            TestContext.True(!ParityGate.Run(input).Pass, "MANUAL without a note is an error");
            input.AllowlistLines = new[] { row + "\treviewed: the delay is 6 frames in M1 (D-M1-99)" };
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=1 unused=0", ParityGate.Run(input).Verdict, "MANUAL with a note");
            input.AllowlistLines = new[] { "method-changed\tDeadCameraPatch::Run|Void()\t" + m.Groups[1].Value + "\t" + m.Groups[2].Value + "\tPIN\t02" };
            TestContext.True(!ParityGate.Run(input).Pass, "a non-MANUAL row does not accept unexplained hunks");
        }

        public static void TestGateCounterSignatureMap(TestContext t)
        {
            const string RKey = "CoopBossTargetPatch::BeforeDisposeSlot|Void(Int32)";
            const string CKey = "CoopBossTargetPatch::BeforeDisposeSlot|Void(Int32,Int32)";
            const string RMeta = "flags=Private, Static, HideBySig;impl=IL;sig=00:Void(Int32);params=[1:slot:None];attrs=[];maxstack=8;initlocals=False";
            const string CMeta = "flags=Private, Static, HideBySig;impl=NoInlining, NoOptimization;sig=00:Void(Int32,Int32);params=[1:slot:None,2:__tcCounterSub:Optional, HasDefault:const=Int32:0];attrs=[];maxstack=8;initlocals=False";
            var r = new Dump().T("CoopBossTargetPatch", TMeta).Mt(RKey, RMeta, "ldarg.0", "call PartWork::Dispose|Void(Int32)", "ret")
                .Mt("CoopBossTargetPatch::Direct|Void()", MMeta, "ldc.i4.1", "call " + RKey, "ret");
            var c = new Dump().T("CoopBossTargetPatch", TMeta).Mt(CKey, CMeta, "ldc.i4.s 30", "ldarg.1", Hit2, "ldarg.0", "call PartWork::Dispose|Void(Int32)", "ret")
                .Mt("CoopBossTargetPatch::Direct|Void()", MMeta, "ldc.i4.1", "ldc.i4.0", "call " + CKey, "ret")
                .Mt("CoopBossTargetPatch::__tcCounter_BeforeDisposeSlot_1|Void(Int32)", RMeta, "ldarg.0", "ldc.i4.1", "call " + CKey, "ret");
            var input = Input(r, c, "CoopBossTargetPatch");
            input.PatchMethodsLines = new[] { "30\t0\t22-BossTarget\tprefix\tCoopBossTargetPatch::BeforeDisposeSlot\tdirect", "30\t1\t22-BossTarget\tprefix\tCoopBossTargetPatch::BeforeDisposeSlot\tX::DisposeClientSlot" };
            var res = ParityGate.Run(input);
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0", res.Verdict, "verdict (" + string.Join(" / ", res.Report) + ")");
            TestContext.True(res.Summary.Single().Contains("COUNTER=4") && res.Summary.Single().Contains("JITP=1"), "counts: " + res.Summary.Single());
            var entry = input.C.Methods["CoopBossTargetPatch::__tcCounter_BeforeDisposeSlot_1|Void(Int32)"].Single();
            entry.Body[1].Op = "ldc.i4.2";
            entry.Body[1].Text = "ldc.i4.2";
            TestContext.True(!ParityGate.Run(input).Pass, "an entry with the wrong constant is unexplained");
            entry.Body[1].Op = "ldc.i4.1";
            entry.Body[1].Text = "ldc.i4.1";
            input.PatchMethodsLines = new string[0];
            TestContext.True(!ParityGate.Run(input).Pass, "without the multi-target row the methods do not pair");
        }

        public static void TestGateHelperSignatureMap(TestContext t)
        {
            const string RKey = "CoopSyncFixes::Patch|Void(HarmonyLib.Harmony,System.Type,String,String)";
            const string CKey = "CoopSyncFixes::Patch|Void(TwinCells.Platform.ModuleId,System.Type,String,String)";
            var r = new Dump().T("CoopSyncFixes", TMeta).Mt(RKey, MMeta.Replace("Void()", "Void(HarmonyLib.Harmony,System.Type,String,String)"), "ret")
                .Mt("CoopSyncFixes::Install|Void()", MMeta, "ldarg.0", "ldsfld CoopSyncFixes::Mobs:System.Type", "ldstr \"Hook_Mob_onDie\"", "ldstr \"Pre\"", "call " + RKey, "ret");
            var c = new Dump().T("CoopSyncFixes", TMeta).Mt(CKey, MMeta.Replace("Void()", "Void(TwinCells.Platform.ModuleId,System.Type,String,String)"), "ret")
                .Mt("CoopSyncFixes::Install|Void()", MMeta, "ldc.i4.2", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldstr \"Pre\"", "call " + CKey, "ret");
            var input = Input(r, c, "CoopSyncFixes");
            input.SigmapLines = new[] { "02\tHELPER\t" + RKey + "\t" + CKey + "\tCSF Patch helper takes the module id (D-M1-23)",
                                        "02\tHELPER\tCoopSyncFixes::Mobs:System.Type\tMobsSynchronization\tthe run-time field Mobs held typeof(MobsSynchronization)" };
            var res = ParityGate.Run(input);
            // the sigmap row pairs the helper with its new signature (metadata class HELPER) and explains the call site
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0", res.Verdict, "verdict (" + string.Join(" / ", res.Report) + ")");
            TestContext.True(res.Summary.Single().Contains("HELPER=2"), "HELPER at the call site and on the helper: " + res.Summary.Single());
            input.SigmapLines = new string[0];
            TestContext.True(!ParityGate.Run(input).Pass, "without the sigmap row the helper does not pair");
            input.SigmapLines = new[] { "02\tHELPER\t" + RKey + "\t" + CKey + "\tCSF Patch helper takes the module id (D-M1-23)" };
            TestContext.True(!ParityGate.Run(input).Pass, "without the Type binding row the call site is not HELPER");
        }

        // ================================================================ M1 B1 review fixes
        // The negative samples are the adversarial hunks of the B1 parity verification (offline verification,
        // adversarial-hunks.txt: A1 ... A18, A-H1, L2g) and the shapes of its end-to-end mutants e4 and e5; each is a
        // behaviour change no plumbing class may explain.
        const string GetMethodBF = "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)";
        const string Empty = "call System.Array::Empty|!!0[]()`1<System.Type>";
        const string HubMethod = "call TwinCells.Platform.HookHub::Method|System.Reflection.MethodBase(System.Type,String,System.Type[])";
        const string HubAdd = "call TwinCells.Platform.HookHub::Add|Void(TwinCells.Platform.ModuleId,System.Delegate)";
        const string HubAddEvent = "call TwinCells.Platform.HookHub::AddEvent|Void(TwinCells.Platform.ModuleId,System.Reflection.EventInfo,System.Delegate,System.Reflection.MethodBase)";
        const string AddHandler = "callvirt System.Reflection.EventInfo::AddEventHandler|Void(Object,System.Delegate)";

        // HOOK is a one-to-one conversion: a dropped or an extra install is no plumbing (A11, A12, A12b, A12c, e4, e5)
        public static void TestHookDroppedOrExtraInstallIsUnexplained(TestContext t)
        {
            var part2 = new ClassContext { ModuleIdValue = 2 };
            Unexplained(M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop")), M(Tail));
            Unexplained(M(Tail), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)), part2);
            Unexplained(M(Tail), M(With("ldc.i4.2", "ldnull", "ldftn Part::OnFoo|Void(Object)", "newobj Hook_Foo/orig::.ctor|Void(Object,IntPtr)", HubAdd)), part2);
            Unexplained(M(With("ldnull", "ldftn Part::OnFoo|Void(Object)", "newobj Hook_Foo/orig::.ctor|Void(Object,IntPtr)", "call Hook_Foo::remove_Event|Void(Hook_Foo/orig)")), M(Tail));
            // e4: DeathSoundPatch::HookNative without `ev.AddEventHandler(null, handler);`
            string[] e4Head = { "ldloc.3", "callvirt System.Reflection.EventInfo::get_EventHandlerType|System.Type()", "call DeathSoundPatch::ObserverAdapter|System.Delegate(System.Type)", "stloc.s 4" };
            string[] e4Tail = { "ldsfld DeathSoundPatch::NativeHooks:System.Collections.Generic.List`1<System.Reflection.EventInfo>", "ldloc.3", "callvirt System.Collections.Generic.List`1<System.Reflection.EventInfo>::Add|Void(!0)", "ret" };
            Unexplained(M(e4Head.Concat(new[] { "ldloc.3", "ldnull", "ldloc.s 4", AddHandler }).Concat(e4Tail).ToArray()), M(e4Head.Concat(e4Tail).ToArray()));
            // e5: LobbyColorTint::BindRender without `ev.AddEventHandler(null, hook);`
            string[] e5Head = { "ldloc.s 8", "call System.Runtime.CompilerServices.RuntimeHelpers::PrepareDelegate|Void(System.Delegate)" };
            string[] e5Tail = { "ldloc.1", "stsfld LobbyColorTint::_renderEvent:System.Reflection.EventInfo", "ldloc.s 8", "stsfld LobbyColorTint::_renderHook:System.Delegate", "ret" };
            Unexplained(M(e5Head.Concat(new[] { "ldloc.1", "ldnull", "ldloc.s 8", AddHandler }).Concat(e5Tail).ToArray()), M(e5Head.Concat(e5Tail).ToArray()));
            // control: the same install converted to HookHub.AddEvent (the null target and the ModuleId constant that the
            // LCS splits off join the HOOK hunk)
            Explained("HOOK", M(e5Head.Concat(new[] { "ldloc.1", "ldnull", "ldloc.s 8", AddHandler }).Concat(e5Tail).ToArray()),
                                   M(e5Head.Concat(new[] { "ldc.i4.2", "ldloc.1", "ldloc.s 8", "ldnull", HubAddEvent }).Concat(e5Tail).ToArray()), part2);
            TestContext.True(IlClassify.InstallBalance(new Hunk { Removed = { MK("P::X|Void()", "", HarmonyPatch).Body[0] } }, Ctx()) != null, "a removed Harmony.Patch alone is unbalanced");
        }

        // A neutral instruction rides along in an explained hunk only as an argument of an owned instruction, unchanged on
        // both sides, or as the store of an owned value (A1, A1b, A2, A2b, A3, A17, L2g)
        public static void TestNeutralRideAlongIsUnexplained(TestContext t)
        {
            const string Use = "call PartWork::Use|Void(System.Reflection.MethodBase,Int32)";
            Unexplained(M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", GetMethodBF, "ldc.i4.5", Use)),
                        M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", Empty, HubMethod, "ldc.i4.6", Use)));
            Unexplained(M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", GetMethodBF, "brfalse.s @8", "ldarg.0", "call PartWork::Run|Void(Part)")),
                        M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", Empty, HubMethod, "brtrue.s @8", "ldarg.0", "call PartWork::Run|Void(Part)")));
            Unexplained(M("ldloc.0", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "ldc.i4.0", "stloc.s 5", "ldloc.2", Matched, "ldloc.1", "ret"));
            Unexplained(M("ldloc.0", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "ldnull", "starg.s 1", "ldloc.2", Matched, "ldloc.1", "ret"));
            Unexplained(M(Tail), M(With("ldstr \"p2.select.enter\"", "call TwinCells.Diagnostics.LastStep::Enter|Void(String)", "ldnull", "starg.s 1")));
            Unexplained(M("ldarg.0", "ldarg.1", "call ModCore.Mods.ModBase::.ctor|Void(ModCore.Mods.ModInfo)", "ret"),
                        M("ldarg.0", "call System.Object::.ctor|Void()", "ldnull", "starg.s 0", "ret"));
            Unexplained(M("ldloc.0", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "call Game::get_ResetWorld|Int32()", "pop", "ldloc.2", Matched, "ldloc.1", "ret"));
            // controls: the same conversions without the passenger
            Explained("TARGET", M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", GetMethodBF, "ldc.i4.5", Use)),
                                M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", Empty, HubMethod, "ldc.i4.5", Use)));
            // (review round 2: the count is a local, a field or a System collection's Count/Length, so the control reads a
            // List's Count instead of an arbitrary getter)
            // (M1 B3a, gap G-B3-2: the list is a local the method writes from a call)
            const string Items = "call PartWork::Items|System.Collections.Generic.List`1<Int32>()";
            Explained("REPORT", M(Items, "stloc.2", "ldloc.0", "ldloc.1", "ret"), M(Items, "stloc.2", "ldloc.0", "ldc.i4.s 4", "ldloc.2", "callvirt System.Collections.Generic.List`1<Int32>::get_Count|Int32()", Matched, "ldloc.1", "ret"), Reported("Part::Do"));
        }

        // A10: the hunk merge cannot carry a changed constant along with a split conversion
        public static void TestMergeCannotAbsorbAChangedConstant(TestContext t) => Unexplained(
            M(With("ldstr \"HandleLine\"", "ldc.i4.5", "ldtoken NetNode", TypeOf, "ldc.i4.s 60", GetMethodBF, "stloc.0")),
            M(With("ldc.i4.6", "ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", Empty, HubMethod, "stloc.0")));

        // A4: an added branch may skip the removed check (see TestPinPositive), not shared code
        public static void TestAddedBranchMustNotSkipSharedCode(TestContext t) =>
            Unexplained(PinR(), M("br.s @3", "ldarg.0", "call PartWork::Run|Void(Part)", "ret"));

        // A5: GATE keeps the policy constant
        public static void TestGatePolicyConstant(TestContext t)
        {
            Explained("GATE", M(With("ldc.i4.2", "newobj CoopPackRuntime.PartGate::.ctor|Void(Int32)", "stsfld Part::_gate:CoopPackRuntime.PartGate")),
                              M(With("ldc.i4.2", "newobj TwinCells.Platform.FaultGate::.ctor|Void(Int32)", "stsfld Part::_gate:TwinCells.Platform.FaultGate")), GateCtx());
            Unexplained(M(With("ldc.i4.2", "newobj CoopPackRuntime.PartGate::.ctor|Void(Int32)", "stsfld Part::_gate:CoopPackRuntime.PartGate")),
                        M(With("ldc.i4.3", "newobj TwinCells.Platform.FaultGate::.ctor|Void(Int32)", "stsfld Part::_gate:TwinCells.Platform.FaultGate")), GateCtx());
        }

        // A6: REFL keeps a read a read; the typed member belongs to the type the reflection looked in
        public static void TestReflDirectionAndOwner(TestContext t)
        {
            Unexplained(ReflR(), M(With("ldnull", "stsfld CoopSyncFixes::DeadOnClient:System.Collections.Generic.HashSet`1<Int32>", "ldnull", "stloc.0")));
            Unexplained(ReflR(), M(With("ldsfld Other.CoopSyncFixes::DeadOnClient:System.Collections.Generic.HashSet`1<Int32>", "stloc.0")));
        }

        // A18: FIND matches the full type name
        public static void TestFindFullName(TestContext t) => Unexplained(
            M(With("ldstr \"CoopSyncFixes\"", "call CoopPackRuntime.PackParts::FindType|System.Type(String)", "stloc.0")),
            M(With("ldtoken Other.CoopSyncFixes", TypeOf, "stloc.0")));

        // A-H1: the typeof at a HELPER site names the type the run-time Type field held; the ModuleId is the part's
        public static void TestHelperTypeBindingAndModuleId(TestContext t)
        {
            var ctx = HelperCtx();
            Unexplained(HelperR(), M(With("ldc.i4.s 19", "ldtoken HeroSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldstr \"BeforeMobDie\"", NewPatch)), ctx);
            var part2 = HelperCtx(); part2.ModuleIdValue = 2;
            Unexplained(HelperR(), HelperC(), part2);   // ldc.i4.s 19 in part 02
            var part19 = HelperCtx(); part19.ModuleIdValue = 19;
            Explained("HELPER", HelperR(), HelperC(), part19);
        }

        // StackFlow: a typeof receiver of System.Type's instance methods is consumed by the call (Roslyn emits `call`)
        public static void TestStackFlow(TestContext t)
        {
            var m = M("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", "call System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)", "stloc.0", "ret");
            var f = StackFlow.Of(m);
            TestContext.True(f.Ok, "the flow is followed");
            TestContext.Equal("4", string.Join(",", f.Consumers[1]), "GetTypeFromHandle -> the GetMethod receiver");
            TestContext.Equal("4", string.Join(",", f.Consumers[3]), "the BindingFlags constant -> GetMethod");
            TestContext.Equal("5", string.Join(",", f.Consumers[4]), "GetMethod -> stloc");
            var bad = StackFlow.Of(M("ldc.i4.1", "brtrue.s @3", "ldc.i4.2", "ret"));
            TestContext.True(!bad.Ok, "two paths with different stack depths are not followed");
        }

        // ================================================================ M1 B1 review round 2
        // The negative samples are the adversarial hunks and end-to-end mutants of the B1 round-2 parity verification
        // (offline verification: adv/Adv.cs P3i, P3j, P3l, P5, P5b, P7, P7b, P7c, P8, P8b, P9, P10, W1, W2;
        // mut/m2-hook-swap and m4-crumb-drop-return, here with their IL shape).
        const string HarmonyPatch6 = "callvirt HarmonyLib.Harmony::Patch|System.Reflection.MethodInfo(System.Reflection.MethodBase,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod,HarmonyLib.HarmonyMethod)";
        const string HMCtor = "newobj HarmonyLib.HarmonyMethod::.ctor|Void(System.Type,String)";
        const string HubPostfix = "call TwinCells.Platform.HookHub::Postfix|HarmonyLib.HarmonyMethod(System.Type,String,Int32,String[],String[])";
        const string Enter = "call TwinCells.Diagnostics.LastStep::Enter|Void(String)";
        const string Exit = "call TwinCells.Diagnostics.LastStep::Exit|Void(String)";

        // HOOK compares the install arguments position by position (finding: a regression of B1R-5 let a merged hunk swap
        // the prefix and the postfix)
        public static void TestHookArgumentsByPosition(TestContext t)
        {
            // P5: a prefix becomes a postfix
            Unexplained(M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldloc.1", "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop")),
                        M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)), new ClassContext { ModuleIdValue = 2 });
            // P5b: a prefix becomes a finalizer
            Unexplained(M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken PartPatches", TypeOf, "ldstr \"Pre\"", HMCtor, "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop")),
                        M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldnull", "ldnull", "ldtoken PartPatches", TypeOf, "ldstr \"Pre\"", HMCtor, HubPatch)), new ClassContext { ModuleIdValue = 2 });
            // the LobbyCap mutant (LobbyCap.cs:102 `harmony.Patch(target, postfix: patch)`, R-opt's real Harmony.Patch with
            // ilmanipulator; harmony V2, target V6, patch V7 as in LobbyCap::Install)
            string[] head = { "ldloc.2", "call A::Keep|Void(Object)", "ldloc.s 6", "call A::Keep|Void(Object)", "ldloc.s 7", "call A::Keep|Void(Object)" };
            IlMethod Loop(params string[] mid) => M(head.Concat(mid).Concat(Tail).ToArray());
            var r = Loop("ldloc.2", "ldloc.s 6", "ldnull", "ldloc.s 7", "ldnull", "ldnull", "ldnull", HarmonyPatch6, "pop");
            Unexplained(r, Loop("ldc.i4.s 10", "ldloc.2", "ldloc.s 6", "ldloc.s 7", "ldnull", "ldnull", "ldnull", HubPatch), new ClassContext { ModuleIdValue = 10 });
            Explained("HOOK,HOOK", r, Loop("ldc.i4.s 10", "ldloc.2", "ldloc.s 6", "ldnull", "ldloc.s 7", "ldnull", "ldnull", HubPatch), new ClassContext { ModuleIdValue = 10 });
            // Harmony's ilmanipulator has no HookHub counterpart: a non-null one cannot be dropped
            Unexplained(Loop("ldloc.2", "ldloc.s 6", "ldnull", "ldnull", "ldnull", "ldnull", "ldloc.s 7", HarmonyPatch6, "pop"),
                        Loop("ldc.i4.s 10", "ldloc.2", "ldloc.s 6", "ldnull", "ldnull", "ldnull", "ldnull", HubPatch), new ClassContext { ModuleIdValue = 10 });
            // another Harmony instance
            Unexplained(r, Loop("ldc.i4.s 10", "ldloc.s 6", "ldloc.s 6", "ldnull", "ldloc.s 7", "ldnull", "ldnull", HubPatch), new ClassContext { ModuleIdValue = 10 });
            // a HookHub designator of another kind in a slot: HarmonyMethod(typeof(P), "Pre") as the prefix -> Postfix(...)
            Unexplained(M(With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken PartPatches", TypeOf, "ldstr \"Pre\"", HMCtor, "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop")),
                        M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken PartPatches", TypeOf, "ldstr \"Pre\"", "ldc.i4.m1", "ldnull", "ldnull", HubPostfix, "ldnull", "ldnull", "ldnull", HubPatch)),
                        new ClassContext { ModuleIdValue = 2 });
            // a native add keeps its handler (e5 shape with another local as the handler)
            string[] e5Head = { "ldloc.s 8", "call System.Runtime.CompilerServices.RuntimeHelpers::PrepareDelegate|Void(System.Delegate)", "ldloc.s 9", "call A::Keep|Void(Object)" };
            string[] e5Tail = { "ldloc.1", "stsfld LobbyColorTint::_renderEvent:System.Reflection.EventInfo", "ldloc.s 8", "stsfld LobbyColorTint::_renderHook:System.Delegate", "ret" };
            Unexplained(M(e5Head.Concat(new[] { "ldloc.1", "ldnull", "ldloc.s 8", AddHandler }).Concat(e5Tail).ToArray()),
                        M(e5Head.Concat(new[] { "ldc.i4.2", "ldloc.1", "ldloc.s 9", "ldnull", HubAddEvent }).Concat(e5Tail).ToArray()), new ClassContext { ModuleIdValue = 2 });
        }

        // BREADCRUMB removes a ret only as the exit of its try/finally (finding: an early return could be dropped, P8, and
        // one added, P8b); the only local is the return-value carrier (finding: a local copy rode along, P9)
        public static void TestBreadcrumbExitConversion(TestContext t)
        {
            // positive: if (x) return; Run(); -> Enter; try { if (x) return; Run(); } finally { Exit; }
            Explained("BREADCRUMB,BREADCRUMB,BREADCRUMB,BREADCRUMB",
                M("ldarg.0", "brtrue.s @3", "ret", "ldarg.0", "call PartWork::Run|Void(Part)", "ret"),
                M("ldstr \"p1.x.enter\"", Enter, "ldarg.0", "brtrue.s @5", "leave.s @11", "ldarg.0", "call PartWork::Run|Void(Part)", "leave.s @11",
                  "ldstr \"p1.x.exit\"", Exit, "endfinally", "ret", "eh Finally try=2+6 h=8+3"));
            // positive: a value carried across the finally (stloc before the leave, ldloc before the exit ret)
            Explained("BREADCRUMB,BREADCRUMB,BREADCRUMB",
                M("ldarg.0", "call PartWork::Get|Int32(Part)", "ret"),
                M("ldstr \"p1.v.enter\"", Enter, "ldarg.0", "call PartWork::Get|Int32(Part)", "stloc.0", "leave.s @9", "ldstr \"p1.v.exit\"", Exit, "endfinally",
                  "ldloc.0", "ret", "eh Finally try=2+4 h=6+3"));
            // P8 (the CoopDiagHooks.cs:132 mutant): `if (!Published) return;` -> `if (!Published) LastStep.Exit(..);`
            Unexplained(M("ldarg.0", "brtrue.s @3", "ret", "ldarg.0", "call PartWork::Run|Void(Part)", "ret"),
                        M("ldarg.0", "brtrue.s @4", "ldstr \"p1.x.exit\"", Exit, "ldarg.0", "call PartWork::Run|Void(Part)", "ret"));
            // P8b: an unconditional early return added after an exit mark
            Unexplained(M("ldarg.0", "call PartWork::Run|Void(Part)", "ret"),
                        M("ldstr \"p1.x.exit\"", Exit, "ret", "ldarg.0", "call PartWork::Run|Void(Part)", "ret"));
            // P9: local 0 = local 1 inside the breadcrumb try
            Unexplained(M("ldc.i4.1", "stloc.0", "ldc.i4.2", "stloc.1", "call A::X|Void()", "ldloc.0", "call A::Use|Void(Int32)", "ret"),
                        M("ldstr \"p1.a.enter\"", Enter, "ldc.i4.1", "stloc.0", "ldc.i4.2", "stloc.1", "ldloc.1", "stloc.0", "ldloc.0", "stloc.1", "call A::X|Void()", "ldloc.0", "call A::Use|Void(Int32)",
                          "leave.s @17", "ldstr \"p1.a.exit\"", Exit, "endfinally", "ret", "eh Finally try=2+12 h=14+3"));
            // control: the same try/finally without the copy
            Explained("BREADCRUMB,BREADCRUMB,BREADCRUMB",
                M("ldc.i4.1", "stloc.0", "ldc.i4.2", "stloc.1", "call A::X|Void()", "ldloc.0", "call A::Use|Void(Int32)", "ret"),
                M("ldstr \"p1.a.enter\"", Enter, "ldc.i4.1", "stloc.0", "ldc.i4.2", "stloc.1", "call A::X|Void()", "ldloc.0", "call A::Use|Void(Int32)",
                  "leave.s @13", "ldstr \"p1.a.exit\"", Exit, "endfinally", "ret", "eh Finally try=2+8 h=10+3"));
        }

        // TARGET keeps the member kind and name (finding: getter -> setter, method -> constructor, method -> getter)
        public static void TestTargetKeepsMemberKind(TestContext t)
        {
            const string HubGetter = "call TwinCells.Platform.HookHub::Getter|System.Reflection.MethodBase(System.Type,String)";
            const string HubSetter = "call TwinCells.Platform.HookHub::Setter|System.Reflection.MethodBase(System.Type,String)";
            const string HubCtor = "call TwinCells.Platform.HookHub::Ctor|System.Reflection.MethodBase(System.Type,System.Type[])";
            var getter = M(With("ldtoken NetNode", TypeOf, "ldstr \"Clients\"", "callvirt System.Type::GetProperty|System.Reflection.PropertyInfo(String)",
                                "callvirt System.Reflection.PropertyInfo::GetGetMethod|System.Reflection.MethodInfo()", "stloc.0"));
            Explained("TARGET", getter, M(With("ldtoken NetNode", TypeOf, "ldstr \"Clients\"", HubGetter, "stloc.0")));
            Unexplained(getter, M(With("ldtoken NetNode", TypeOf, "ldstr \"Clients\"", HubSetter, "stloc.0")));                // P7
            Unexplained(TargetR(), M(With("ldtoken NetNode", TypeOf, Empty, HubCtor, "stloc.0")));                             // P7b
            Unexplained(TargetR(), M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", HubGetter, "stloc.0")));          // P7c
            // the designator takes the lookup's name: a name held in another local is another member (no string to compare)
            string[] names = { "ldloc.1", "call A::Keep|Void(Object)", "ldloc.2", "call A::Keep|Void(Object)" };
            var byLocal = M(names.Concat(new[] { "ldtoken NetNode", TypeOf, "ldloc.1", "ldc.i4.s 60", GetMethodBF, "stloc.0" }).Concat(Tail).ToArray());
            Unexplained(byLocal, M(names.Concat(new[] { "ldtoken NetNode", TypeOf, "ldloc.2", Empty, HubMethod, "stloc.0" }).Concat(Tail).ToArray()));
            Explained("TARGET", byLocal, M(names.Concat(new[] { "ldtoken NetNode", TypeOf, "ldloc.1", Empty, HubMethod, "stloc.0" }).Concat(Tail).ToArray()));
        }

        // HELPER keeps the call site's name strings and their nullness (finding P10: the target name became null)
        public static void TestHelperKeepsNameStrings(TestContext t)
        {
            var part19 = HelperCtx(); part19.ModuleIdValue = 19;
            Unexplained(HelperR(), M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldnull", "ldstr \"BeforeMobDie\"", NewPatch)), part19);
            // a name where there was none
            var rNull = M(With("ldarg.0", "ldsfld CoopSyncFixes::Mobs:System.Type", "ldstr \"Hook_Mob_onDie\"", "ldnull", NewPatch));
            Unexplained(rNull, M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldstr \"BeforeMobDie\"", NewPatch)), part19);
            // control: a null that stays null
            Explained("HELPER", rNull, M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldnull", NewPatch)), part19);
        }

        // REFL needs the reflected type (finding P3j: a Type local, no typeof removed, any owner passed)
        public static void TestReflNeedsTheReflectedType(TestContext t)
        {
            const string Invoke = "callvirt System.Reflection.MethodBase::Invoke|Object(Object,Object[])";
            Unexplained(M(With("ldloc.0", "ldstr \"Reset\"", "ldc.i4.s 24", GetMethodBF, "ldnull", "ldnull", Invoke, "pop")), M(With("call Evil.Anything::Reset|Void()")));
            // the method's FIND lookup resolved the type: var t = FindType("CoopSyncFixes"); ...; t.GetMethod("Reset").Invoke(null, null)
            var rFind = M(With("ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stloc.0", "ldloc.0", "call A::Keep|Void(Object)",
                               "ldloc.0", "ldstr \"Reset\"", "ldc.i4.s 24", GetMethodBF, "ldnull", "ldnull", Invoke, "pop"));
            // review round 5: the typed form is `Present(19) ? typeof(CoopSyncFixes) : null`
            Explained("FIND,REFL", rFind, M(With("ldc.i4.s 19", HostPresent, "brtrue.s @5", "ldnull", "br.s @7", "ldtoken CoopSyncFixes", TypeOf, "stloc.0", "ldloc.0", "call A::Keep|Void(Object)", "call CoopSyncFixes::Reset|Void()")), P(7));
            Unexplained(rFind, M(With("ldc.i4.s 19", HostPresent, "brtrue.s @5", "ldnull", "br.s @7", "ldtoken CoopSyncFixes", TypeOf, "stloc.0", "ldloc.0", "call A::Keep|Void(Object)", "call Evil.Anything::Reset|Void()")), P(7));
        }

        // CTX removes path computations only; REPORT's count is a local, a field or a collection's Count/Length (P3l, P3i)
        public static void TestCtxAndReportWhitelists(TestContext t)
        {
            Unexplained(M(With("call System.AppContext::get_BaseDirectory|String()", "ldstr \"coremod/data/CoopPadFix\"", "call System.IO.Path::Combine|String(String,String)",
                               "call System.IO.Directory::CreateDirectory|System.IO.DirectoryInfo(String)", "pop")),
                        M(With("ldsfld Pad::Context:TwinCells.Platform.ModuleContext", "callvirt TwinCells.Platform.ModuleContext::get_DataRoot|String()", "pop")));
            Unexplained(M("ldloc.0", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "call Evil.World::get_ResetEverything|Int32()", Matched, "ldloc.1", "ret"));
        }

        // A ModuleHost.Present/TypeIfPresent call takes the ModuleId of the module it asks about, mapped through R-opt's
        // parts.tsv and type-origin.tsv (finding W1/W2: every such cross-part site failed as "not the part's own id")
        static ParityResult CrossPart(string folder, string[] rBody, string[] cBody)
        {
            var r = new Dump().T("PartX", TMeta).Mt("PartX::Do|Void()", MMeta, rBody);
            var c = new Dump().T("PartX", TMeta).Mt("PartX::Do|Void()", MMeta, cBody);
            LoadLists();
            return ParityGate.Run(new ParityInput
            {
                RulesLines = ruleLines, HookHubApiLines = hubLines,
                R = r.Side(), C = c.Side(), COrigins = new[] { "PartX\tparts/" + folder },
                ROrigins = new[] { "PartX\tparts/" + folder, "CoopSyncFixes\tparts/19-SyncFixes", "CoopSyncFixes/Nested\tparts/19-SyncFixes" },
                RTypeFiles = new[] { "PartX\tparts/" + folder + "/PartX.cs" },
                PartNames = new[] { "07-Frame\tCoopFrameFix", "10-Lobby\tCoopLobby", "19-SyncFixes\tCoopSyncFixes" },
            });
        }
        public static void TestModuleIdOfAnotherModule(TestContext t)
        {
            const string TypeIfPresent = "call TwinCells.Platform.ModuleHost::TypeIfPresent|System.Type(TwinCells.Platform.ModuleId,String)";
            const string PackPresent = "call CoopPackRuntime.PackParts::Present|Boolean(String)";
            const string Present = "call TwinCells.Platform.ModuleHost::Present|Boolean(TwinCells.Platform.ModuleId)";
            const string Pass = "G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0";
            // W1: part 07 reads CSF through TypeIfPresent(19, "CoopSyncFixes") (review round 4: the SRC form FindType(part, type))
            var w1 = CrossPart("07-Frame", With("ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stloc.0"), With("ldc.i4.s 19", "ldstr \"CoopSyncFixes\"", TypeIfPresent, "stloc.0"));
            TestContext.Equal(Pass, w1.Verdict, "W1 (" + string.Join(" / ", w1.Report) + ")");
            TestContext.True(!CrossPart("07-Frame", With("ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stloc.0"), With("ldc.i4.s 17", "ldstr \"CoopSyncFixes\"", TypeIfPresent, "stloc.0")).Pass, "W1 with ModuleId 17 fails");
            // W2: part 10 asks whether part 07 (CoopFrameFix) is present: Present(7) (the verifier's sample said 30, which is
            // CoopTransitionGate, so it fails)
            var w2 = CrossPart("10-Lobby", With("ldstr \"CoopFrameFix\"", PackPresent, "stloc.0"), With("ldc.i4.7", Present, "stloc.0"));
            TestContext.Equal(Pass, w2.Verdict, "W2 (" + string.Join(" / ", w2.Report) + ")");
            TestContext.True(!CrossPart("10-Lobby", With("ldstr \"CoopFrameFix\"", PackPresent, "stloc.0"), With("ldc.i4.s 30", Present, "stloc.0")).Pass, "W2 with ModuleId 30 fails");
            // a HookHub install keeps the own-id rule
            TestContext.True(!CrossPart("10-Lobby", With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop"),
                                                    With("ldc.i4.s 19", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)).Pass, "HookHub.Patch with another part's id fails");
        }

        // ================================================================ M1 B1 review round 3 ("fail closed")
        // The negative samples are the round-3 findings (offline verification): the PIN guards
        // D1, D2, D4, D5, the GATE drops D6, D7 and the shape of mutant m2-gate-drop-install, the HOOK store B10 and the
        // shape of mutant m3-hook-null-harmony, the REPORT getter B9, the DERIVED local change C5, and HookHub.Add (F8).
        static ParityResult Gate1(string[] rBody, string[] cBody, string folder = "02-DeadCamera", string type = "Part")
        {
            var r = new Dump().T(type, TMeta).Mt(type + "::Do|Void()", MMeta, rBody);
            var c = new Dump().T(type, TMeta).Mt(type + "::Do|Void()", MMeta, cBody);
            LoadLists();
            return ParityGate.Run(new ParityInput
            {
                R = r.Side(), C = c.Side(), ROrigins = new[] { type + "\tparts/" + folder }, COrigins = new[] { type + "\tparts/" + folder },
                RTypeFiles = new[] { type + "\tparts/" + folder + "/" + type + ".cs" }, PartNames = new[] { folder + "\tPartName" },
                RulesLines = ruleLines, HookHubApiLines = hubLines,
            });
        }
        const string Fail1 = "G-PARITY: FAIL parts=1 unexplained=1 allowlist=0 unused=0";
        const string Pass1 = "G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0";

        // PIN: an ordinary guard is no pin, whatever its names say (D1 `if(_pingPending) return;`, D2 `IsShaking`, D4 an
        // IsNullOrEmpty argument check with "Skipping ...", D5 a File.Exists check with "Mapping ..."); the support APIs of a
        // pin check belong to it only when a real pin decides them
        public static void TestPinNeedsRealPinMaterial(TestContext t)
        {
            string[] d1 = { "ldsfld LobbySession::_pingPending:Boolean", "brfalse.s @3", "ret" };
            string[] d2 = { "call LobbySession::get_IsShaking|Boolean()", "brfalse.s @3", "ret" };
            string[] d4 = { "ldarg.1", "call System.String::IsNullOrEmpty|Boolean(String)", "brfalse.s @6", "ldstr \"Skipping join: empty lobby id\"", "newobj System.ArgumentException::.ctor|Void(String)", "throw" };
            string[] d5 = { "ldloc.0", "call System.IO.File::Exists|Boolean(String)", "brtrue.s @6", "ldstr \"Mapping file missing\"", "call PartLog::Info|Void(String)", "ret" };
            foreach (var d in new[] { d1, d2, d4, d5 }) Unexplained(M(With(d)), M(Tail));
            TestContext.Equal(Fail1, Gate1(With(d1), Tail).Verdict, "D1 through the gate");
            // the same guard next to a real pin check in one hunk does not ride along
            Unexplained(M(With("ldsfld Part::PinPath:String", "call CoopPackRuntime.PackPins::Sha256|String(String)", "ldstr \"" + Hex64 + "\"",
                "call System.String::op_Inequality|Boolean(String,String)", "brfalse.s @8", "ldstr \"pin\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw",
                "ldsfld LobbySession::_pingPending:Boolean", "brfalse.s @11", "ret")), M(Tail));
            // control: a File.Exists that guards the pin (`if(!File.Exists(p) || Hash(p) != Pin) throw ...`) is PIN
            Explained("PIN", M(With("ldloc.0", "call System.IO.File::Exists|Boolean(String)", "brfalse.s @8", "ldloc.0", "call DeadCameraPatch::Hash|String(String)",
                "ldstr \"" + Hex64 + "\"", "call System.String::op_Inequality|Boolean(String,String)", "brfalse.s @11",
                "ldstr \"CoopDeadCameraFix requires exact community0.5.1/native35.13.5\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw")), M(Tail));
            // a removed store into a local that kept code reads is no plumbing (review round 3)
            Unexplained(M("ldstr \"" + Hex64 + "\"", "call CoopPackRuntime.PackPins::Sha256|String(String)", "stloc.0", "ldloc.0", "call A::B|Void(Object)", "ret"),
                        M("ldloc.0", "call A::B|Void(Object)", "ret"));
        }

        // GATE: only the old gate types of infra.md 1.5, member by member through the B2 map (D6 CoopTransitionGate.ArmTransition
        // -> FaultGate.Allow, D7 a dropped CoopTransitionGate._armed store, m2 PositionGate.Install -> FaultGate.Allow)
        public static void TestGateOnlyListedGateTypes(TestContext t)
        {
            string[] d6r = { "call CoopTransitionGate::ArmTransition|Void()" }, d6c = { "call TwinCells.Platform.FaultGate::Allow|Boolean()", "pop" };
            Unexplained(M(With(d6r)), M(With(d6c)), GateCtx());
            TestContext.Equal(Fail1, Gate1(With(d6r), With(d6c), "30-TransitionGate", "CoopTransitionGate").Verdict, "D6 through the gate");
            Unexplained(M(With("ldc.i4.1", "stsfld CoopTransitionGate::_armed:Boolean")), M(Tail), GateCtx());
            Unexplained(M(With("call PositionGate::Install|Void()")), M(With("call TwinCells.Platform.FaultGate::Allow|Boolean()", "pop")), GateCtx());
            Unexplained(M(With("ldsfld CoopReviveCostLogGate::Shared:CoopReviveCostLogGate", "callvirt CoopReviveCostLogGate::Allow|Boolean()", "pop")),
                        M(With("ldsfld Part::_gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::Allow|Boolean()", "pop")), GateCtx());
            // a listed gate member without its map row (PartGate has none: the pack runtime's gate) is not GATE either
            Unexplained(M(With("ldsfld Part::_gate:CoopPackRuntime.PartGate", "callvirt CoopPackRuntime.PartGate::Ok|Void()")),
                        M(With("ldsfld Part::_gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::Ok|Void()")));
        }

        // ---------------------------------------------------------------- GATE member map (M1 B2c, gap G-B2-1)
        // The repository's rows (no stand-in): CoopDiagWatchdog's gate (SRC CoopDiag/CoopDiagWatchdog.cs:14, 30-49) and a
        // volatile Tripped field read (CoopBossTargetPatch); each negative changes one thing of the correct conversion.
        const string DiagCtor = "newobj CoopDiagFaultGate::.ctor|Void(String)";
        const string FgCtor = "newobj TwinCells.Platform.FaultGate::.ctor|Void(String,TwinCells.Platform.FaultPolicy)";
        const string RGate = "ldsfld CoopDiagWatchdog::Gate:CoopDiagFaultGate", CGate = "ldsfld CoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate";
        static string Policy(string name) => "ldsfld TwinCells.Platform.FaultPolicies::" + name + ":TwinCells.Platform.FaultPolicy";
        static IlMethod CctorR() => M(With("ldstr \"watchdog\"", DiagCtor, "stsfld CoopDiagWatchdog::Gate:CoopDiagFaultGate"));
        static IlMethod CctorC(string owner, string policy) => M(With(owner, policy, FgCtor, "stsfld CoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate"));

        public static void TestGateMapConstructor(TestContext t)
        {
            Explained("GATE", CctorR(), CctorC("ldstr \"watchdog\"", Policy("Diag")));
            Unexplained(CctorR(), CctorC("ldstr \"watchdog\"", Policy("Standard")));                           // wrong threshold (policy)
            Unexplained(CctorR(), CctorC("ldstr \"heartbeat\"", Policy("Diag")));                              // the gate's name changes
            Unexplained(CctorR(), M(With("ldstr \"watchdog\"", "ldstr \"Diag\"", "ldc.i4.3", "ldc.i4.s 21", "conv.i8",
                "newobj TwinCells.Platform.FaultPolicy::.ctor|Void(String,Int32,Int64)", FgCtor, "stsfld CoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate")));   // a computed policy
            // a gate without a name gets a constant owner (NameplateFaultGate: Standard)
            Explained("GATE", M(With("newobj NameplateFaultGate::.ctor|Void()", "stsfld NameplatePatch::Gate:NameplateFaultGate")),
                M(With("ldstr \"CoopNameplateFix\"", Policy("Standard"), FgCtor, "stsfld NameplatePatch::Gate:TwinCells.Platform.FaultGate")));
            Unexplained(M(With("newobj NameplateFaultGate::.ctor|Void()", "stsfld NameplatePatch::Gate:NameplateFaultGate")),
                M(With("ldarg.0", Policy("Standard"), FgCtor, "stsfld NameplatePatch::Gate:TwinCells.Platform.FaultGate")));
        }

        public static void TestGateMapMembers(TestContext t)
        {
            // Fault() -> FaultEdge() (true once, at the trip); Tripped; Ok
            Explained("GATE", M(With(RGate, "callvirt CoopDiagFaultGate::Fault|Boolean()", "brfalse.s @5")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::FaultEdge|Boolean()", "brfalse.s @5")));
            Unexplained(M(With(RGate, "callvirt CoopDiagFaultGate::Fault|Boolean()", "brfalse.s @5")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::Fail|Boolean()", "brfalse.s @5")));   // wrong member
            Explained("GATE", M(With(RGate, "callvirt CoopDiagFaultGate::get_Tripped|Boolean()", "brfalse.s @5")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::get_Tripped|Boolean()", "brfalse.s @5")));
            Explained("GATE", M(With(RGate, "callvirt CoopDiagFaultGate::Ok|Void()")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::Ok|Void()")));
            Unexplained(M(With(RGate, "callvirt CoopDiagFaultGate::Ok|Void()")), M(Tail));                                                      // dropped gate call
            // the Int32 total: (int)gate.Faults, the conv.i4 its row names; without it, or a conversion no row names, fails
            Explained("GATE", M(With(RGate, "callvirt CoopDiagFaultGate::get_Total|Int32()", "stloc.0")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::get_Faults|Int64()", "conv.i4", "stloc.0")));
            Unexplained(M(With(RGate, "callvirt CoopDiagFaultGate::get_Total|Int32()", "stloc.0")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::get_Faults|Int64()", "stloc.0")));
            Unexplained(M(With(RGate, "callvirt CoopDiagFaultGate::get_Tripped|Boolean()", "stloc.0")), M(With(CGate, "callvirt TwinCells.Platform.FaultGate::get_Tripped|Boolean()", "conv.i4", "stloc.0")));
            // the conversion belongs to its row's pair: DeathSound's Int64 Total maps to Faults without one, so a conv.i4
            // there (the CoopDiag row converts the same C member) is a narrowing no row asks for
            Unexplained(M(With("ldsfld DeathSoundPatch::FaultState:DeathSoundRules/FaultGate", "callvirt DeathSoundRules/FaultGate::get_Total|Int64()", "stloc.0")),
                        M(With("ldsfld DeathSoundPatch::FaultState:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::get_Faults|Int64()", "conv.i4", "stloc.0")));
            Explained("GATE", M(With("ldsfld DeathSoundPatch::FaultState:DeathSoundRules/FaultGate", "callvirt DeathSoundRules/FaultGate::get_Total|Int64()", "stloc.0")),
                              M(With("ldsfld DeathSoundPatch::FaultState:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::get_Faults|Int64()", "stloc.0")));
            // an overload with another return shape is another member (Nameplate's Fail(out, out); the matched ldloca pair
            // splits the site into two GATE hunks: the field read and the call)
            var npR = M(With("ldsfld NameplatePatch::Gate:NameplateFaultGate", "ldloca.s 0", "ldloca.s 1", "callvirt NameplateFaultGate::Fail|Void(Boolean&,Boolean&)"));
            AllExplained(npR, M(With("ldsfld NameplatePatch::Gate:TwinCells.Platform.FaultGate", "ldloca.s 0", "ldloca.s 1", "callvirt TwinCells.Platform.FaultGate::Fail|Void(Boolean&,Boolean&)")));
            Unexplained(npR, M(With("ldsfld NameplatePatch::Gate:TwinCells.Platform.FaultGate", "ldloca.s 0", "ldloca.s 1", "callvirt TwinCells.Platform.FaultGate::FailReport|System.ValueTuple`2<Boolean,Boolean>()")));
            Unexplained(npR, M(With("ldsfld NameplatePatch::Gate:TwinCells.Platform.FaultGate", "ldloca.s 0", "ldloca.s 1", "callvirt TwinCells.Platform.FaultGate::Fail|Boolean()")));     // same name, another overload
            // a volatile field read becomes the property: the removed volatile. prefix goes with the read it prefixes
            Explained("GATE", M(With("ldsfld CoopBossTargetPatch::Gate:CoopBossTargetFaultGate", "volatile.", "ldfld CoopBossTargetFaultGate::Tripped:Boolean", "brfalse.s @6")),
                M(With("ldsfld CoopBossTargetPatch::Gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::get_Tripped|Boolean()", "brfalse.s @5")));
            Unexplained(M(With("volatile.", "ldsfld Part::_seen:Boolean", "pop")), M(With("ldsfld Part::_seen:Boolean", "pop")));               // a prefix alone is no gate
        }

        // B2 review round 1 (finding "the GATE member map accepts a LobbyCore/Opt gate conversion that drops the fault log
        // lines"): until B8/B11 decide the Sink wiring, no row maps the old Fail(Exception) (LobbyCore.cs:66-72 and
        // OptCore.cs:66-72 logged through LobbyCore.Warn / OptCore.Warn; FaultGate.Fail(Exception) logs only through Sink).
        // Both directions fail closed: the lossy conversion (no Sink) and the one that keeps the lines (a Sink added).
        // M1 B8a (gap G2-B8-1, the reviewed Sink form; parity-rules.tsv gate-sink and the Fail(Exception) gate-member row): one
        // test in each direction. LobbyCore's gates: a Fail(Exception) site maps member to member, and the constructor converts
        // only with the Sink the gate-sink row names (dup; ldsfld LobbyCore::GateSink; callvirt set_Sink); the lossy constructor
        // (no Sink: the part's fault lines vanish), another sink field, a computed delegate and a Sink outside a constructor stay
        // unexplained. OptFaultGate has no gate-sink row and no Fail(Exception) row (B11): both its forms stay unexplained.
        public static void TestGateMapLoggingFailFailsClosed(TestContext t)
        {
            const string Sink = "callvirt TwinCells.Platform.FaultGate::set_Sink|Void(System.Action`1<String>)";
            // M1 B11-pre (gap G2-B11-1): OptFaultGate::Fail(Exception) has its row now, valid with the gate-sink form (OptCore::GateSink)
            Explained("GATE,GATE", M(With("ldsfld OptHost/HostItem::Gate:OptFaultGate", "ldloc.0", "callvirt OptFaultGate::Fail|Boolean(System.Exception)", "pop")),
                              M(With("ldsfld OptHost/HostItem::Gate:TwinCells.Platform.FaultGate", "ldloc.0", "callvirt TwinCells.Platform.FaultGate::Fail|Boolean(System.Exception)", "pop")));
            Explained("GATE,GATE", M(With("ldsfld LobbyCap::Gate:FaultGate", "ldloc.0", "callvirt FaultGate::Fail|Boolean(System.Exception)", "pop")),
                              M(With("ldsfld LobbyCap::Gate:TwinCells.Platform.FaultGate", "ldloc.0", "callvirt TwinCells.Platform.FaultGate::Fail|Boolean(System.Exception)", "pop")));
            var rCtor = M(With("ldstr \"LobbyCap\"", "newobj FaultGate::.ctor|Void(String)", "stsfld LobbyCap::Gate:FaultGate"));
            // the reviewed form
            Explained("GATE", rCtor, M(With("ldstr \"LobbyCap\"", Policy("Standard"), FgCtor, "dup", "ldsfld LobbyCore::GateSink:System.Action`1<String>", Sink,
                                            "stsfld LobbyCap::Gate:TwinCells.Platform.FaultGate")));
            // lossy: no Sink
            Unexplained(rCtor, M(With("ldstr \"LobbyCap\"", Policy("Standard"), FgCtor, "stsfld LobbyCap::Gate:TwinCells.Platform.FaultGate")));
            // another sink field
            Unexplained(rCtor, M(With("ldstr \"LobbyCap\"", Policy("Standard"), FgCtor, "dup", "ldsfld LobbyCore::OtherSink:System.Action`1<String>", Sink,
                                      "stsfld LobbyCap::Gate:TwinCells.Platform.FaultGate")));
            // a computed delegate
            Unexplained(rCtor, M(With("ldstr \"LobbyCap\"", Policy("Standard"), FgCtor, "dup", "ldnull", "ldftn LobbyCore::WarnLine|Void(String)",
                                      "newobj System.Action`1<String>::.ctor|Void(Object,IntPtr)", Sink, "stsfld LobbyCap::Gate:TwinCells.Platform.FaultGate")));
            // a Sink set at a Fail site (no constructor in the hunk)
            Unexplained(M(With("ldsfld LobbyCap::Gate:FaultGate", "ldloc.0", "callvirt FaultGate::Fail|Boolean(System.Exception)", "pop")),
                        M(With("ldsfld LobbyCap::Gate:TwinCells.Platform.FaultGate", "dup", "ldsfld LobbyCore::GateSink:System.Action`1<String>", Sink, "ldloc.0",
                               "callvirt TwinCells.Platform.FaultGate::Fail|Boolean(System.Exception)", "pop")));
            // OptFaultGate's constructor with LobbyCore's Sink: its gate-sink row names OptCore::GateSink (M1 B11-pre), so another sink is unexplained
            var rOpt = M(With("ldstr \"OptClient\"", "newobj OptFaultGate::.ctor|Void(String)", "stsfld OptClient::Gate:OptFaultGate"));
            Unexplained(rOpt, M(With("ldstr \"OptClient\"", Policy("Standard"), FgCtor, "dup", "ldsfld LobbyCore::GateSink:System.Action`1<String>", Sink,
                               "stsfld OptClient::Gate:TwinCells.Platform.FaultGate")));
            // M1 B11-pre: the reviewed form of part 20 (OptCore.GateSink), and without its Sink (lossy)
            Explained("GATE", rOpt, M(With("ldstr \"OptClient\"", Policy("Standard"), FgCtor, "dup", "ldsfld OptCore::GateSink:System.Action`1<String>", Sink,
                                            "stsfld OptClient::Gate:TwinCells.Platform.FaultGate")));
            Unexplained(rOpt, M(With("ldstr \"OptClient\"", Policy("Standard"), FgCtor, "stsfld OptClient::Gate:TwinCells.Platform.FaultGate")));
            // the members that do not log keep their rows
            Explained("GATE", M(With("ldsfld LobbyCap::Gate:FaultGate", "callvirt FaultGate::Ok|Void()")), M(With("ldsfld LobbyCap::Gate:TwinCells.Platform.FaultGate", "callvirt TwinCells.Platform.FaultGate::Ok|Void()")));
        }

        // B2 review round 1 (finding "FaultGate cannot support the one-line PadFixGate subclass"): PadFixGate stays a
        // FaultGate subclass with a live public field Tripped (the C-side pad probe reads it), so a site that turns the
        // field read into FaultGate.get_Tripped lost that field and is unexplained; the inherited members and
        // Fail -> FaultEdge are GATE
        public static void TestGateMapPadFixSubclass(TestContext t)
        {
            const string Pad = "ldsfld PadFixStatus::PadGate:PadFixGate";
            Unexplained(M(With(Pad, "volatile.", "ldfld PadFixGate::Tripped:Boolean", "brfalse.s @6")),
                        M(With(Pad, "callvirt TwinCells.Platform.FaultGate::get_Tripped|Boolean()", "brfalse.s @5")));
            Explained("GATE", M(With(Pad, "callvirt PadFixGate::Ok|Void()")), M(With(Pad, "callvirt TwinCells.Platform.FaultGate::Ok|Void()")));
            Explained("GATE", M(With(Pad, "callvirt PadFixGate::get_Faults|Int64()", "stloc.0")), M(With(Pad, "callvirt TwinCells.Platform.FaultGate::get_Faults|Int64()", "stloc.0")));
            Explained("GATE", M(With(Pad, "callvirt PadFixGate::Fail|Boolean()", "brfalse.s @5")), M(With(Pad, "callvirt TwinCells.Platform.FaultGate::FaultEdge|Boolean()", "brfalse.s @5")));
            Unexplained(M(With(Pad, "callvirt PadFixGate::Fail|Boolean()", "brfalse.s @5")), M(With(Pad, "callvirt TwinCells.Platform.FaultGate::Fail|Boolean()", "brfalse.s @5")));
        }

        // structural rows: a gate field retyped FaultGate (field-removed + field-added, GATE) and a removed old gate type
        public static void TestGateMapStructuralRows(TestContext t)
        {
            const string FMeta = "flags=Public, Static, InitOnly";
            var r = new Dump().T("CoopDiagWatchdog", TMeta).F("CoopDiagWatchdog::Gate:CoopDiagFaultGate", FMeta).Mt("CoopDiagWatchdog::Run|Void()", MMeta, "ret")
                              .T("NameplateFaultGate", TMeta).Mt("NameplateFaultGate::Ok|Void()", MMeta, "ret");
            var c = new Dump().T("CoopDiagWatchdog", TMeta).F("CoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate", FMeta).Mt("CoopDiagWatchdog::Run|Void()", MMeta, "ret");
            var input = Input(r, c, "CoopDiagWatchdog", "NameplateFaultGate");
            var res = ParityGate.Run(input);
            var rep = string.Join("\n", res.Report);
            string Hash(string kind, string key, int group) => Regex.Match(rep, "UNEXPLAINED " + Regex.Escape(kind + "\t" + key) + @"\t(\S+)\t(\S+)").Groups[group].Value;
            string fr = "field-removed\tCoopDiagWatchdog::Gate:CoopDiagFaultGate\t-\t" + Hash("field-removed", "CoopDiagWatchdog::Gate:CoopDiagFaultGate", 2);
            string fa = "field-added\tCoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate\t" + Hash("field-added", "CoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate", 1) + "\t-";
            string tr = "type-removed\tNameplateFaultGate\t-\t" + Hash("type-removed", "NameplateFaultGate", 2);
            TestContext.True(!res.Pass && res.Unexplained == 3, "three structural differences without rows: " + res.Verdict);
            input.AllowlistLines = new[] { fr + "\tGATE\t02", fa + "\tGATE\t02", tr + "\tGATE\t02" };
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=3 unused=0", ParityGate.Run(input).Verdict, "GATE rows for the retyped gate field and the removed gate type");
            // GATE does not label a field that was no gate, or a removed type that is no gate type
            var r2 = new Dump().T("CoopDiagWatchdog", TMeta).F("CoopDiagWatchdog::Gate:CoopDiagStallTracker", FMeta).Mt("CoopDiagWatchdog::Run|Void()", MMeta, "ret")
                               .T("CoopDiagLog", TMeta).Mt("CoopDiagLog::Ok|Void()", MMeta, "ret");
            var in2 = Input(r2, c, "CoopDiagWatchdog", "CoopDiagLog");
            var rep2 = string.Join("\n", ParityGate.Run(in2).Report);
            string Hash2(string kind, string key, int group) => Regex.Match(rep2, "UNEXPLAINED " + Regex.Escape(kind + "\t" + key) + @"\t(\S+)\t(\S+)").Groups[group].Value;
            in2.AllowlistLines = new[] { "field-removed\tCoopDiagWatchdog::Gate:CoopDiagStallTracker\t-\t" + Hash2("field-removed", "CoopDiagWatchdog::Gate:CoopDiagStallTracker", 2) + "\tGATE\t02",
                                         "field-added\tCoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate\t" + Hash2("field-added", "CoopDiagWatchdog::Gate:TwinCells.Platform.FaultGate", 1) + "\t-\tGATE\t02",
                                         "type-removed\tCoopDiagLog\t-\t" + Hash2("type-removed", "CoopDiagLog", 2) + "\tGATE\t02" };
            var res2 = ParityGate.Run(in2);
            TestContext.True(!res2.Pass && res2.Unexplained == 3, "GATE on a non-gate field and a non-gate type: " + res2.Verdict + " | " + string.Join(" | ", res2.Report.Where(l => l.Contains("CLASS"))));
        }

        // HOOK: a store to a Harmony field rides along no more (B10, the m3-hook-null-harmony shape: the conversion plus
        // `_harmony = null`); the conversion alone (m3c) stays HOOK
        public static void TestHookAddsNoHarmonyStore(TestContext t)
        {
            var part2 = new ClassContext { ModuleIdValue = 2 };
            string[] r = With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop");
            string[] c = With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch, "ldnull", "stsfld Part::_harmony:HarmonyLib.Harmony");
            Unexplained(M(r), M(c), part2);
            TestContext.Equal(Fail1, Gate1(r, c).Verdict, "B10 through the gate");
            TestContext.Equal(Pass1, Gate1(r, With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch)).Verdict, "the conversion alone");
            // HookHub.Add is no HookHub install (hookhub-api.tsv; the parts pass rejects it): an AddEventHandler -> Add is unexplained
            string[] e5Head = { "ldloc.s 8", "call System.Runtime.CompilerServices.RuntimeHelpers::PrepareDelegate|Void(System.Delegate)" };
            string[] e5Tail = { "ldloc.1", "stsfld LobbyColorTint::_renderEvent:System.Reflection.EventInfo", "ldloc.s 8", "stsfld LobbyColorTint::_renderHook:System.Delegate", "ret" };
            Unexplained(M(e5Head.Concat(new[] { "ldloc.1", "ldnull", "ldloc.s 8", AddHandler }).Concat(e5Tail).ToArray()),
                        M(e5Head.Concat(new[] { "ldc.i4.2", "ldloc.s 8", HubAdd }).Concat(e5Tail).ToArray()), part2);
        }

        // REPORT: the count is no I/O getter (B9 FileInfo.Length)
        public static void TestReportCountIsListed(TestContext t) =>
            Unexplained(M("ldloc.0", "ldloc.1", "ret"), M("ldloc.0", "ldc.i4.s 4", "ldloc.2", "callvirt System.IO.FileInfo::get_Length|Int64()", "conv.i4", Matched, "ldloc.1", "ret"));

        // DERIVED: a local type change, an added local that no breadcrumb uses, an initlocals change are not explained by a
        // COUNTER hunk (C5, P4f, P4g); a breadcrumb return-value carrier is
        public static void TestDerivedLocalsFollowTheHunks(TestContext t)
        {
            const string R0 = "flags=Private, Static, HideBySig;impl=IL;sig=00:Int32();params=[];attrs=[];maxstack=2;initlocals=True;locals=[Int32]";
            string[] rBody = { "ldc.i4.1", "stloc.0", "ldloc.0", "ret" };
            string[] cBody = { "ldc.i4.s 9", Hit1, "ldc.i4.1", "stloc.0", "ldloc.0", "ret" };
            string Run(string cMeta, string[] r, string[] c, string rMeta = R0) => ParityGate.CompareMethod(MK("P::A|Int32()", rMeta, r), MK("P::A|Int32()", cMeta, c), null, Ctx(Counted("P::A")), out _, out _);
            TestContext.Equal("explained", Run(R0.Replace("impl=IL", "impl=NoInlining, NoOptimization"), rBody, cBody), "control: COUNTER + JITP, same locals");
            TestContext.Equal("unexplained", Run(R0.Replace("locals=[Int32]", "locals=[Int64]"), rBody, cBody), "C5: Int32 -> Int64");
            TestContext.Equal("unexplained", Run(R0.Replace("locals=[Int32]", "locals=[Int32,Boolean]"), rBody, cBody), "an added local next to a COUNTER hunk");
            TestContext.Equal("unexplained", Run(R0.Replace("initlocals=True", "initlocals=False"), rBody, cBody), "initlocals changed");
            // the carrier of a breadcrumb exit: the value kept in an added local across the finally
            const string RV = "flags=Private, Static, HideBySig;impl=IL;sig=00:Int32();params=[];attrs=[];maxstack=8;initlocals=False";
            TestContext.Equal("explained", ParityGate.CompareMethod(MK("P::V|Int32()", RV, "ldarg.0", "call PartWork::Get|Int32(Part)", "ret"),
                MK("P::V|Int32()", RV.Replace("initlocals=False", "initlocals=True;locals=[Int32]"), "ldstr \"p1.v.enter\"", Enter, "ldarg.0", "call PartWork::Get|Int32(Part)", "stloc.0", "leave.s @9",
                   "ldstr \"p1.v.exit\"", Exit, "endfinally", "ldloc.0", "ret", "eh Finally try=2+4 h=6+3"), null, Ctx(), out _, out _), "breadcrumb carrier");
        }

        // the lists are exact: an owner with generic arguments matches its row without them; a type's nested types inherit
        public static void TestRulesMatchExactly(TestContext t)
        {
            TestContext.Equal("System.Collections.Generic.List`1::get_Count", IlClassify.MemberKey(M("callvirt System.Collections.Generic.List`1<Int32>::get_Count|Int32()").Body[0]), "generic owner");
            TestContext.Equal("A`1/B::C", IlClassify.MemberKey(M("call A`1<System.Collections.Generic.List`1<Int32>>/B::C|Void()").Body[0]), "nested generic owner");
            var r = RealRules();
            TestContext.True(r.TypeListed("proxyv-type", "DeadCameraProxyFingerprint/Result") && !r.TypeListed("proxyv-type", "DeadCameraProxyFingerprintX"), "nested types inherit, prefixes do not");
            TestContext.True(r.HubRole("TwinCells.Platform.HookHub::Patch") == "install" && r.HubRole("TwinCells.Platform.HookHub::Add") == null, "HookHub roles");
        }

        // ================================================================ M1 B1 review round 4 ("fail closed", second pass)
        // The negative samples are the round-4 parity findings (offline verification: N-TRANS-1, -1',
        // -2, N-HOOK-1 ... -6, N-PIN-1/2, N-PROXYV-1/2, N-REFL-1/2, N-ILREAD-1, N-CTX-1', N-HELPER-1/2, N-TARGET-2,
        // N-FIND-1', N-REPORT-1, N-BC-1, N-DROP-2, and the shapes of the end-to-end mutants e1-trans-anystate and
        // e2-unpatch-prefix-only); the positive controls are the SRC shapes the round-4 verifier found wrongly rejected
        // (N-TRANS-1'c / e1c, P-HOOK-HM, P-HOOK-EV, P-HOOK-GM, P-HOOK-2x / e3, N-HOOK-1c/2c, P-REFL-CACHED, P-ILREAD-NC,
        // N-CTX-1c with `call get_Info`, N-HELPER-2c).
        const string TypeIfPresentM = "call TwinCells.Platform.ModuleHost::TypeIfPresent|System.Type(TwinCells.Platform.ModuleId,String)";
        const string TypeAnyStateM = "call TwinCells.Platform.ModuleHost::TypeAnyState|System.Type(String)";
        const string HubPrefix = "call TwinCells.Platform.HookHub::Prefix|HarmonyLib.HarmonyMethod(System.Type,String,Int32,String[],String[])";
        const string HMCtorMI = "newobj HarmonyLib.HarmonyMethod::.ctor|Void(System.Reflection.MethodInfo)";
        const string HMPriority = "stfld HarmonyLib.HarmonyMethod::priority:Int32";
        const string GetEvent = "callvirt System.Type::GetEvent|System.Reflection.EventInfo(String)";
        const string HubEvent = "call TwinCells.Platform.HookHub::Event|System.Reflection.EventInfo(System.Type,String)";
        const string HookCtor = "newobj Hooks/hook_onX::.ctor|Void(Object,IntPtr)";
        const string HarmonyUnpatch = "callvirt HarmonyLib.Harmony::Unpatch|Void(System.Reflection.MethodBase,System.Reflection.MethodInfo)";
        const string HubUnpatch = "call TwinCells.Platform.HookHub::Unpatch|Void(TwinCells.Platform.ModuleId,HarmonyLib.Harmony,System.Reflection.MethodBase,System.Reflection.MethodInfo)";
        const string HubUnpatchAll = "call TwinCells.Platform.HookHub::Unpatch|Void(TwinCells.Platform.ModuleId,HarmonyLib.Harmony)";
        const string RemoveHandler = "callvirt System.Reflection.EventInfo::RemoveEventHandler|Void(Object,System.Delegate)";
        const string HubRemove = "call TwinCells.Platform.HookHub::Remove|Void(TwinCells.Platform.ModuleId,System.Reflection.EventInfo,System.Delegate)";
        const string RunC = "call PartWork::Run|Void(Part)", Other = "call PartWork::Other|Void(Part)";
        static ClassContext P(int part) => new ClassContext { ModuleIdValue = part };
        static void AllExplained(IlMethod r, IlMethod c, ClassContext ctx = null)
        {
            var h = Diff(r, c, ctx);
            TestContext.True(h.Count > 0 && h.All(x => x.Class != null), "every hunk explained, got " + Classes(h) + " (" + string.Join(" | ", h.Where(x => x.Class == null).Select(x => x.Why)) + ")");
        }

        // TRANSITIONAL pairs exactly (findings "TRANSITIONAL accepts FindType -> TypeAnyState and swapped names", "the
        // D-M1-17 TypeIfPresent form fails on every real FindType(part, type) site")
        public static void TestTransitionalPairsExactly(TestContext t)
        {
            string[] rOne = { "ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "stsfld PlayerTint::OwnerType:System.Type" };
            Unexplained(M(With(rOne)), M(With("ldstr \"CoopSyncFixes\"", TypeAnyStateM, "stsfld PlayerTint::OwnerType:System.Type")), P(7));            // e1, N-TRANS-1'
            AllExplained(M(With(rOne)), M(With("ldc.i4.s 19", "ldstr \"CoopSyncFixes\"", TypeIfPresentM, "stsfld PlayerTint::OwnerType:System.Type")), P(7));   // e1c, N-TRANS-1'c
            Unexplained(M(With(rOne)), M(With("ldc.i4.s 17", "ldstr \"CoopSyncFixes\"", TypeIfPresentM, "stsfld PlayerTint::OwnerType:System.Type")), P(7));   // another module
            string[] rTwo = { "ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, "ldstr \"CoopFrameFix\"", "ldstr \"PlayerTint\"", FindType2, "call PartWork::Pair|Void(System.Type,System.Type)" };
            Unexplained(M(With(rTwo)), M(With("ldc.i4.7", "ldstr \"PlayerTint\"", TypeIfPresentM, "ldc.i4.s 19", "ldstr \"CoopSyncFixes\"", TypeIfPresentM, "call PartWork::Pair|Void(System.Type,System.Type)")), P(10));   // N-TRANS-2
            AllExplained(M(With(rTwo)), M(With("ldc.i4.s 19", "ldstr \"CoopSyncFixes\"", TypeIfPresentM, "ldc.i4.7", "ldstr \"PlayerTint\"", TypeIfPresentM, "call PartWork::Pair|Void(System.Type,System.Type)")), P(10));
        }

        // HOOK uninstalls keep their arguments (finding "HOOK accepts changed arguments of uninstalls"; e2-unpatch-prefix-only)
        public static void TestHookUninstallsByPosition(TestContext t)
        {
            string[] r = With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldarg.1", "ldarg.2", HarmonyUnpatch);
            Unexplained(M(r), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldarg.3", "ldarg.2", HubUnpatch)), P(2));                 // N-HOOK-3
            Explained("HOOK", M(r), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldarg.1", "ldarg.2", HubUnpatch)), P(2));         // N-HOOK-3c
            Unexplained(M(r), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", HubUnpatchAll)), P(2));                                   // N-HOOK-4
            const string RUnpatch3 = "callvirt HarmonyLib.Harmony::Unpatch|Void(System.Reflection.MethodBase,HarmonyLib.HarmonyPatchType,String)";
            const string CUnpatch3 = "call TwinCells.Platform.HookHub::Unpatch|Void(TwinCells.Platform.ModuleId,HarmonyLib.Harmony,System.Reflection.MethodBase,HarmonyLib.HarmonyPatchType,String)";
            string[] r6 = With("ldsfld Part::_harmony:HarmonyLib.Harmony", "ldsfld Part::_target:System.Reflection.MethodInfo", "ldc.i4.0", "ldstr \"owner\"", RUnpatch3);
            Unexplained(M(r6), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldsfld Part::_target:System.Reflection.MethodInfo", "ldc.i4.1", "ldstr \"owner\"", CUnpatch3)), P(2));   // N-HOOK-6, e2
            AllExplained(M(r6), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldsfld Part::_target:System.Reflection.MethodInfo", "ldc.i4.0", "ldstr \"owner\"", CUnpatch3)), P(2));   // e2c
            string[] rr = With("ldsfld Part::_ev:System.Reflection.EventInfo", "ldnull", "ldnull", "ldftn Part::HandlerA|Void(Object)", HookCtor, RemoveHandler);
            Unexplained(M(rr), M(With("ldc.i4.2", "ldsfld Part::_ev:System.Reflection.EventInfo", "ldnull", "ldftn Part::HandlerB|Void(Object)", HookCtor, HubRemove)), P(2));   // N-HOOK-5
            AllExplained(M(rr), M(With("ldc.i4.2", "ldsfld Part::_ev:System.Reflection.EventInfo", "ldnull", "ldftn Part::HandlerA|Void(Object)", HookCtor, HubRemove)), P(2));
        }

        // HOOK patch designators are compared field by field and explained as arguments of their install (findings "G-PARITY
        // FAILs the correct conversion of the dominant SRC install shapes", N-HOOK-1; the e3s, e3 and e4 shapes)
        public static void TestHookDesignatorsAndArgumentHunks(TestContext t)
        {
            string[] pR = { "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken P", TypeOf, "ldstr \"Pre\"", HMCtor, "dup", "ldc.i4 400", HMPriority, "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop" };
            Unexplained(M(With(pR)), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken P", TypeOf, "ldstr \"Pre\"", "ldc.i4.s 100", "ldnull", "ldnull", HubPrefix, "ldnull", "ldnull", "ldnull", HubPatch)), P(2));   // N-HOOK-1
            AllExplained(M(With(pR)), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken P", TypeOf, "ldstr \"Pre\"", "ldc.i4 400", "ldnull", "ldnull", HubPrefix, "ldnull", "ldnull", "ldnull", HubPatch)), P(2));   // N-HOOK-1c
            // P-HOOK-HM: new HarmonyMethod(typeof(P).GetMethod("Pre", flags)) -> HookHub.Prefix(typeof(P), "Pre")
            string[] hmR = { "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken P", TypeOf, "ldstr \"Pre\"", "ldc.i4.s 40", GetMethodBF, HMCtorMI, "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop" };
            AllExplained(M(With(hmR)), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken P", TypeOf, "ldstr \"Pre\"", "ldc.i4.m1", "ldnull", "ldnull", HubPrefix, "ldnull", "ldnull", "ldnull", HubPatch)), P(2));
            Unexplained(M(With(hmR)), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldtoken P", TypeOf, "ldstr \"Post\"", "ldc.i4.m1", "ldnull", "ldnull", HubPrefix, "ldnull", "ldnull", "ldnull", HubPatch)), P(2));
            // P-HOOK-GM: the minimal conversion keeps the HarmonyMethod; Roslyn calls Type.GetMethod with `call` on a typeof
            const string GetMethodCall = "call System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)";
            AllExplained(M(With("ldloc.2", "ldloc.3", "ldnull", "ldnull", "ldtoken X", TypeOf, "ldstr \"M\"", "ldc.i4.s 40", GetMethodCall, HMCtorMI, "ldnull", HarmonyPatch, "pop")),
                         M(With("ldc.i4.2", "ldloc.2", "ldloc.3", "ldnull", "ldnull", "ldtoken X", TypeOf, "ldstr \"M\"", "ldc.i4.s 40", GetMethodCall, HMCtorMI, "ldnull", HubPatch)), P(2));
            // P-HOOK-2x / e3: the second statement's ModuleId constant at the end of the first install's hunk
            string[] two = { "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldloc.1", "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop",
                             "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.2", "ldloc.3", "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop" };
            AllExplained(M(With(two)), M(With("ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.0", "ldloc.1", "ldnull", "ldnull", "ldnull", HubPatch,
                                               "ldc.i4.2", "ldsfld Part::_harmony:HarmonyLib.Harmony", "ldloc.2", "ldloc.3", "ldnull", "ldnull", "ldnull", HubPatch)), P(2));
            // P-HOOK-EV, N-HOOK-2/2c: typeof(H).GetEvent("onX") -> HookHub.Event(typeof(H), "onX") in an AddEvent conversion
            AllExplained(M(With("ldtoken Hooks", TypeOf, "ldstr \"onX\"", GetEvent, "ldnull", "ldloc.s 8", AddHandler)),
                         M(With("ldc.i4.2", "ldtoken Hooks", TypeOf, "ldstr \"onX\"", HubEvent, "ldloc.s 8", "ldnull", HubAddEvent)), P(2));
            string[] aR = { "ldtoken Hooks", TypeOf, "ldstr \"onX\"", GetEvent, "ldnull", "ldnull", "ldftn Part::HandlerA|Void(Object)", HookCtor, AddHandler };
            Unexplained(M(With(aR)), M(With("ldc.i4.2", "ldtoken Hooks", TypeOf, "ldstr \"onX\"", HubEvent, "ldnull", "ldftn Part::HandlerB|Void(Object)", HookCtor, "ldnull", HubAddEvent)), P(2));
            AllExplained(M(With(aR)), M(With("ldc.i4.2", "ldtoken Hooks", TypeOf, "ldstr \"onX\"", HubEvent, "ldnull", "ldftn Part::HandlerA|Void(Object)", HookCtor, "ldnull", HubAddEvent)), P(2));
            // the slot placeholder finds the slot through the stack flow
            var s = M("ldc.i4.5", "ldtoken X", TypeOf, "call System.Type::GetMethods|System.Reflection.MethodInfo[]()", "ldlen", "conv.i4", Matched, "ret");
            TestContext.Equal("ldc.i4 <slot>", s.Body[0].Text, "Matched slot behind a `call` on a typeof receiver");
        }

        // PIN and PROXYV: no added jump over kept code, no non-pin disjunct (finding N-PIN-1/2, N-PROXYV-1/2)
        public static void TestRemovalClassesKeepGuardedCode(TestContext t)
        {
            const string Sha = "call CoopPackRuntime.PackPins::Sha256|String(String)", StrNe = "call System.String::op_Inequality|Boolean(String,String)", StrEq = "call System.String::op_Equality|Boolean(String,String)";
            Unexplained(M("ldsfld Part::PinPath:String", Sha, "ldstr \"" + Hex64 + "\"", StrNe, "brtrue.s @7", "ldsfld Part::_kill:Boolean", "brfalse.s @8", "ret", "ldarg.0", RunC, "ret"), M("ldarg.0", RunC, "ret"));   // N-PIN-1
            Explained("PIN", M("ldsfld Part::PinPath:String", Sha, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @6", "ret", "ldarg.0", RunC, "ret"), M("ldarg.0", RunC, "ret"));   // N-PIN-1c
            Unexplained(M("ldsfld Part::PinPath:String", Sha, "ldstr \"" + Hex64 + "\"", StrEq, "brfalse.s @7", "ldarg.0", RunC, "ldarg.0", Other, "ret"),
                        M("br.s @3", "ldarg.0", RunC, "ldarg.0", Other, "ret"));                                                                                                     // N-PIN-2
            Unexplained(M("call CorpseRotationProxyCompatibility::Verify|Boolean()", "brfalse.s @4", "ldarg.0", RunC, "ldarg.0", Other, "ret"), M("br.s @3", "ldarg.0", RunC, "ldarg.0", Other, "ret"));   // N-PROXYV-1
            Unexplained(M("call CorpseRotationProxyCompatibility::Verify|Boolean()", "brfalse.s @4", "ldsfld Part::_kill:Boolean", "brfalse.s @5", "ret", "ldarg.0", RunC, "ret"), M("ldarg.0", RunC, "ret"));   // N-PROXYV-2
        }

        // REFL compares the arguments of the converted access, and a cached reflection field needs its REFL binding
        // (findings N-REFL-1/2 and "REFL cannot explain its real SRC sites", P-REFL-CACHED)
        public static void TestReflArgumentsAndBindings(TestContext t)
        {
            const string Invoke = "callvirt System.Reflection.MethodBase::Invoke|Object(Object,Object[])";
            string[] reflR = { "ldtoken CoopSyncFixes", TypeOf, "ldstr \"Reset\"", "ldc.i4.s 24", GetMethodBF, "ldnull", "ldc.i4.1", "newarr System.Object", "dup", "ldc.i4.0", "ldc.i4.5", "box System.Int32", "stelem.ref", Invoke, "pop" };
            Unexplained(M(With(reflR)), M(With("ldc.i4.6", "call CoopSyncFixes::Reset|Void(Int32)")), P(2));      // N-REFL-1
            Explained("REFL", M(With(reflR)), M(With("ldc.i4.5", "call CoopSyncFixes::Reset|Void(Int32)")), P(2));
            string[] setR = { "ldtoken CoopSyncFixes", TypeOf, "ldstr \"DeadOnClient\"", "ldc.i4.s 24", "callvirt System.Type::GetField|System.Reflection.FieldInfo(String,System.Reflection.BindingFlags)", "ldnull", "ldc.i4.1", "box System.Boolean", "callvirt System.Reflection.FieldInfo::SetValue|Void(Object,Object)" };
            Unexplained(M(With(setR)), M(With("ldc.i4.0", "stsfld CoopSyncFixes::DeadOnClient:Boolean")), P(2));  // N-REFL-2
            Explained("REFL", M(With(setR)), M(With("ldc.i4.1", "stsfld CoopSyncFixes::DeadOnClient:Boolean")), P(2));
            // P-REFL-CACHED: (bool)NativeFault.Invoke(null, new object[]{mob}) -> CoopSyncFixes.EliteHasNativeFault(mob), with a binding
            string[] cR = { "ldsfld ShrineLateDeathPatch::NativeFault:System.Reflection.MethodInfo", "ldnull", "ldc.i4.1", "newarr System.Object", "dup", "ldc.i4.0", "ldarg.1", "stelem.ref", Invoke, "unbox.any System.Boolean", "pop" };
            string[] cC = { "ldarg.1", "call CoopSyncFixes::EliteHasNativeFault|Boolean(Mob)", "pop" };
            var bound = P(16); bound.ReflBindings["ShrineLateDeathPatch::NativeFault:System.Reflection.MethodInfo"] = "CoopSyncFixes::EliteHasNativeFault";
            AllExplained(M(With(cR)), M(With(cC)), bound);
            Unexplained(M(With(cR)), M(With(cC)), P(16));                                                         // no binding row
            var other = P(16); other.ReflBindings["ShrineLateDeathPatch::NativeFault:System.Reflection.MethodInfo"] = "CoopSyncFixes::OtherCheck";
            Unexplained(M(With(cR)), M(With(cC)), other);
            Unexplained(M(With(cR)), M(With("ldarg.2", "call CoopSyncFixes::EliteHasNativeFault|Boolean(Mob)", "pop")), bound);   // another argument
        }

        // M1 B9b (gap G-B9-1): part 25's ShrineNames (SRC DeathSoundPatch.cs:415-416) reads part 16's receipt list and each receipt's
        // replica pointer through two cached FieldInfo fields; M1 reads them typed. The REFL bindings of parity-sigmap.tsv name the
        // members; the instance read casts GetValue's object to the member's declaring type (exactly that castclass is dropped from
        // the typed side's target tree, nothing else)
        public static void TestB9bReflCachedFieldsWithCast(TestContext t)
        {
            const string GetValue = "callvirt System.Reflection.FieldInfo::GetValue|Object(Object)", PtrEq = "call System.IntPtr::op_Equality|Boolean(IntPtr,IntPtr)";
            const string RField = "DeathSoundPatch::ShrineReplicaPointer:System.Reflection.FieldInfo", LField = "DeathSoundPatch::ShrineReceipts:System.Reflection.FieldInfo";
            ClassContext Ctx25(string listTo = "ShrineLateDeathPatch::Receipts", string ptrTo = "ShrineLateDeathPatch/Receipt::ReplicaPointer")
            {
                var c = P(25);
                c.COrigins = c.RTypeOrigins = new Dictionary<string, string>(SampleOrigins, StringComparer.Ordinal) { ["ShrineLateDeathPatch"] = "parts/16-ShrineDeath", ["DeathSoundPatch"] = "parts/25-DeathSound" };
                if (listTo != null) c.ReflBindings[LField] = listTo;
                if (ptrTo != null) c.ReflBindings[RField] = ptrTo;
                return c;
            }
            void U(string label, IlMethod r, IlMethod c, ClassContext x) { var h = Diff(r, c, x); TestContext.True(h.Any(y => y.Class == null), label + ": an unexplained hunk expected, got " + Classes(h)); }
            string[] rPtr = { "ldsfld " + RField, "ldloc.1", GetValue, "unbox.any System.IntPtr", "ldarg.0", PtrEq, "pop" };
            string[] Ptr(string cast, string loc = "ldloc.1") => new[] { loc, cast, "ldfld ShrineLateDeathPatch/Receipt::ReplicaPointer:IntPtr", "ldarg.0", PtrEq, "pop" };
            AllExplained(M(With(rPtr)), M(With(Ptr("castclass ShrineLateDeathPatch/Receipt"))), Ctx25());                       // the realistic port
            U("other cast", M(With(rPtr)), M(With(Ptr("castclass ShrineLateDeathPatch/Other"))), Ctx25());                         // a cast to another type
            U("other object", M(With(rPtr)), M(With(Ptr("castclass ShrineLateDeathPatch/Receipt", "ldarg.1"))), Ctx25());             // another target object (ldloc.1 -> ldarg.1; a renumbered local is the same object)
            U("no binding", M(With(rPtr)), M(With(Ptr("castclass ShrineLateDeathPatch/Receipt"))), Ctx25(ptrTo: null));            // no binding row
            U("other member", M(With(rPtr)), M(With(Ptr("castclass ShrineLateDeathPatch/Receipt"))), Ctx25(ptrTo: "ShrineLateDeathPatch/Receipt::NativePointer")); // the binding names another member
            // the static list read: GetValue(null) (is not IList) -> the typed field
            string[] rList = { "ldsfld " + LField, "ldnull", GetValue, "isinst System.Collections.IList", "stloc.0" };
            AllExplained(M(With(rList)), M(With("ldsfld ShrineLateDeathPatch::Receipts:System.Collections.Generic.List`1<ShrineLateDeathPatch/Receipt>", "stloc.0")), Ctx25());
            U("list no binding", M(With(rList)), M(With("ldsfld ShrineLateDeathPatch::Receipts:System.Collections.Generic.List`1<ShrineLateDeathPatch/Receipt>", "stloc.0")), Ctx25(listTo: null));
            U("list other field", M(With(rList)), M(With("ldsfld ShrineLateDeathPatch::Pending:System.Collections.Generic.List`1<ShrineLateDeathPatch/Receipt>", "stloc.0")), Ctx25()); // another field
        }

        // ILREAD reads the same method's IL; its SRC `?.` form is explained (findings N-ILREAD-1, P-ILREAD-NC)
        public static void TestIlreadReceiverAndNullConditional(TestContext t)
        {
            const string Gmb = "callvirt System.Reflection.MethodBase::GetMethodBody|System.Reflection.MethodBody()", Gil = "callvirt System.Reflection.MethodBody::GetILAsByteArray|Byte[]()",
                         IlGet = "call TwinCells.Platform.IlBytes::Get|Byte[](System.Reflection.MethodBase)";
            Unexplained(M(With("ldarg.1", Gmb, Gil, "stloc.0")), M(With("ldarg.2", IlGet, "stloc.0")), P(20));   // N-ILREAD-1
            Explained("ILREAD", M(With("ldarg.1", Gmb, "dup", "brtrue.s @7", "pop", "ldnull", "br.s @8", Gil, "stloc.0")), M(With("ldarg.1", IlGet, "stloc.0")), P(20));   // P-ILREAD-NC
            Unexplained(M(With("ldarg.1", Gmb, "dup", "brtrue.s @7", "pop", "ldnull", "br.s @8", Gil, "stloc.0")), M(With("ldarg.2", IlGet, "stloc.0")), P(20));
        }

        // CTX reads the part's own context; `call ModBase::get_Info` has its receiver (call-instance row) (N-CTX-1', N-CTX-1c)
        public static void TestCtxOwnContext(TestContext t)
        {
            const string DataRoot = "call CoopPadFix::DataRoot|String(ModCore.Mods.ModInfo)", CtxRoot = "callvirt TwinCells.Platform.ModuleContext::get_DataRoot|String()";
            foreach (var info in new[] { "callvirt ModCore.Mods.ModBase::get_Info|ModCore.Mods.ModInfo()", "call ModCore.Mods.ModBase::get_Info|ModCore.Mods.ModInfo()" })
            {
                Unexplained(MK("CoopPadFix::Load|Void()", "", With("ldarg.0", info, DataRoot, "stloc.0")), MK("CoopPadFix::Load|Void()", "", With("ldsfld CoopSyncFixes::Ctx:TwinCells.Platform.ModuleContext", CtxRoot, "stloc.0")), P(27));
                Explained("CTX", MK("CoopPadFix::Load|Void()", "", With("ldarg.0", info, DataRoot, "stloc.0")), MK("CoopPadFix::Load|Void()", "", With("ldsfld CoopPadFix::Ctx:TwinCells.Platform.ModuleContext", CtxRoot, "stloc.0")), P(27));
            }
        }

        // HELPER compares every argument of the helper call position by position (N-HELPER-1/2 and their controls)
        public static void TestHelperArgumentsByPosition(TestContext t)
        {
            const string PatchB = "call CoopSyncFixes::PatchB|Void(TwinCells.Platform.ModuleId,System.Type,String,Boolean)";
            const string Patch2T = "call CoopSyncFixes::Patch2|Void(TwinCells.Platform.ModuleId,System.Type,String,System.Type,String)";
            ClassContext H()
            {
                var c = P(19);
                foreach (var k in new[] { PatchB, Patch2T }) c.HelperKeys.Add(k.Substring(5));
                c.HelperTypes["CoopSyncFixes::Mobs:System.Type"] = "MobsSynchronization"; c.HelperTypes["CoopSyncFixes::Rooms:System.Type"] = "RoomSync";
                return c;
            }
            var rB = M(With("ldarg.0", "ldsfld CoopSyncFixes::Mobs:System.Type", "ldstr \"Hook_Mob_onDie\"", "ldc.i4.1", PatchB));
            Unexplained(rB, M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldc.i4.0", PatchB)), H());     // N-HELPER-1
            AllExplained(rB, M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"Hook_Mob_onDie\"", "ldc.i4.1", PatchB)), H());
            var r2 = M(With("ldarg.0", "ldsfld CoopSyncFixes::Mobs:System.Type", "ldstr \"A\"", "ldsfld CoopSyncFixes::Rooms:System.Type", "ldstr \"B\"", Patch2T));
            Unexplained(r2, M(With("ldc.i4.s 19", "ldtoken RoomSync", TypeOf, "ldstr \"A\"", "ldtoken MobsSynchronization", TypeOf, "ldstr \"B\"", Patch2T)), H());   // N-HELPER-2
            AllExplained(r2, M(With("ldc.i4.s 19", "ldtoken MobsSynchronization", TypeOf, "ldstr \"A\"", "ldtoken RoomSync", TypeOf, "ldstr \"B\"", Patch2T)), H());   // N-HELPER-2c
        }

        // TARGET compares the names of Nested and Dccm designators too (N-TARGET-2)
        public static void TestTargetNestedNames(TestContext t)
        {
            const string HubNested = "call TwinCells.Platform.HookHub::Nested|System.Reflection.MethodBase(System.Type,String)";
            const string Two = "call PartWork::Two|Void(System.Reflection.MethodBase,System.Reflection.MethodBase)";
            var r = M(With("ldtoken NetNode", TypeOf, "ldstr \"Send\"", "ldc.i4.s 60", GetMethodBF, "ldtoken NetNode", TypeOf, "ldstr \"Recv\"", "ldc.i4.s 60", GetMethodBF, Two));
            Unexplained(r, M(With("ldtoken NetNode", TypeOf, "ldstr \"Recv\"", HubNested, "ldtoken NetNode", TypeOf, "ldstr \"Send\"", HubNested, Two)));
            AllExplained(r, M(With("ldtoken NetNode", TypeOf, "ldstr \"Send\"", HubNested, "ldtoken NetNode", TypeOf, "ldstr \"Recv\"", HubNested, Two)));
        }

        // FIND keeps a comparison's operator (N-FIND-1')
        public static void TestFindKeepsTheComparison(TestContext t)
        {
            const string TypeEq = "call System.Type::op_Equality|Boolean(System.Type,System.Type)", TypeNe = "call System.Type::op_Inequality|Boolean(System.Type,System.Type)";
            const string GetTypeV = "callvirt System.Object::GetType|System.Type()";
            // review round 5: with the "typed + Present" form of FindType
            var r = M(With("ldarg.1", GetTypeV, "ldstr \"CoopSyncFixes\"", "ldstr \"CoopSyncFixes\"", FindType2, TypeEq, "brfalse.s @9", "ldarg.0", Other));
            Unexplained(r, M(With("ldarg.1", GetTypeV, "ldc.i4.s 19", HostPresent, "brtrue.s @7", "ldnull", "br.s @9", "ldtoken CoopSyncFixes", TypeOf, TypeNe, "brfalse.s @13", "ldarg.0", Other)), P(7));
            AllExplained(r, M(With("ldarg.1", GetTypeV, "ldc.i4.s 19", HostPresent, "brtrue.s @7", "ldnull", "br.s @9", "ldtoken CoopSyncFixes", TypeOf, TypeEq, "brfalse.s @13", "ldarg.0", Other)), P(7));
        }

        // REPORT's count is computed, inside a reported transpiler only (N-REPORT-1); COUNTER only in a counted method (C3)
        public static void TestReportAndCounterNeedTheirRows(TestContext t)
        {
            var r = M(With(Find, "stloc.1", "ldloc.0", "call PartWork::Emit|Void(Int32)"));
            Unexplained(r, M(With(Find, "stloc.1", "ldloc.0", "call PartWork::Emit|Void(Int32)", "ldc.i4.3", "ldc.i4.1", Matched)), Reported("Part::Do"));   // N-REPORT-1
            Explained("REPORT", r, M(With(Find, "stloc.1", "ldloc.0", "call PartWork::Emit|Void(Int32)", "ldc.i4.3", "ldloc.1", Matched)), Reported("Part::Do"));
            Unexplained(r, M(With(Find, "stloc.1", "ldloc.0", "call PartWork::Emit|Void(Int32)", "ldc.i4.3", "ldloc.1", Matched)), Reported("Part::Other"));
            // C3: a hand-written Hit at the entry of a method that is no patch method
            Unexplained(M(Tail), M(With("ldc.i4.1", Hit1)), Counted("HandHit::Pre"));
            Explained("COUNTER", MK("HandHit::Pre|Void()", "", Tail), MK("HandHit::Pre|Void()", "", With("ldc.i4.1", Hit1)), Counted("HandHit::Pre"));
        }

        // BREADCRUMB: the hunk that replaces a removed ret jumps only to the exit (N-BC-1)
        public static void TestBreadcrumbEarlyReturnJumpsToTheExit(TestContext t)
        {
            const string Enter = "call TwinCells.Diagnostics.LastStep::Enter|Void(String)", Exit = "call TwinCells.Diagnostics.LastStep::Exit|Void(String)";
            var r = MK("Part::Do|Void(Boolean)", "", "ldarg.1", "brfalse.s @5", "ldarg.0", RunC, "ret", "ldarg.0", Other, "ret");
            Unexplained(r, MK("Part::Do|Void(Boolean)", "", "ldstr \"p2.a.enter\"", Enter, "ldarg.1", "brfalse.s @8", "ldarg.0", RunC, "leave.s @8", "leave.s @14", "ldarg.0", Other, "leave.s @14",
                "ldstr \"p2.a.exit\"", Exit, "endfinally", "ret", "eh Finally try=0+11 h=11+3"), P(2));
            AllExplained(r, MK("Part::Do|Void(Boolean)", "", "ldstr \"p2.a.enter\"", Enter, "ldarg.1", "brfalse.s @7", "ldarg.0", RunC, "leave.s @13", "ldarg.0", Other, "leave.s @13",
                "ldstr \"p2.a.exit\"", Exit, "endfinally", "ret", "eh Finally try=0+10 h=10+3"), P(2));
        }

        // structural allowlist rows carry only the class that explains them; a list error shows on the verdict line
        // (N-DROP-2; minor findings "G-PARITY FAIL lines carry no count for list errors")
        public static void TestStructuralRowsAndVerdict(TestContext t)
        {
            var r = new Dump().T("PartX", TMeta).T("PartX/Inner", TMeta).Mt("PartX::Do|Void()", MMeta, "ret").Mt("PartX/Inner::Go|Void()", MMeta, "ldarg.0", "ret");
            var c = new Dump().T("PartX", TMeta).Mt("PartX::Do|Void()", MMeta, "ret");
            var input = Input(r, c, "PartX");
            var refHash = Regex.Match(string.Join("\n", ParityGate.Run(input).Report), @"UNEXPLAINED type-removed\tPartX/Inner\t-\t([0-9A-F]{16})").Groups[1].Value;
            TestContext.True(refHash.Length == 16, "report names the R hash");
            input.AllowlistLines = new[] { "type-removed\tPartX/Inner\t-\t" + refHash + "\tPIN\t02" };
            TestContext.True(!ParityGate.Run(input).Pass, "a type-removed row labelled PIN fails (N-DROP-2)");
            input.AllowlistLines = new[] { "type-removed\tPartX/Inner\t-\t" + refHash + "\tDROP\t02" };
            input.OrderLines = new[] { "1\t02-DeadCamera\tPartX.cs\t-\tdeleted" };
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=1 unused=0", ParityGate.Run(input).Verdict, "DROP with the deleted file");
            input.AllowlistLines = new[] { "type-removed\tPartX/Inner\t-\t" + refHash + "\tPROXYV+DROP\t02" };
            TestContext.True(!ParityGate.Run(input).Pass, "PROXYV on a type that is no proxyv-type row fails");
            // a field removed under PIN must be pin material
            var rf = new Dump().T("PartX", TMeta).F("PartX::_ping:Boolean", "flags=Private, Static").Mt("PartX::Do|Void()", MMeta, "ret");
            var cf = new Dump().T("PartX", TMeta).Mt("PartX::Do|Void()", MMeta, "ret");
            var fin = Input(rf, cf, "PartX");
            var fh = Regex.Match(string.Join("\n", ParityGate.Run(fin).Report), @"UNEXPLAINED field-removed\tPartX::_ping:Boolean\t-\t([0-9A-F]{16})").Groups[1].Value;
            fin.AllowlistLines = new[] { "field-removed\tPartX::_ping:Boolean\t-\t" + fh + "\tPIN\t02" };
            TestContext.True(fh.Length == 16 && !ParityGate.Run(fin).Pass, "a non-pin field removed under PIN fails");
            fin.AllowlistLines = new[] { "field-removed\tPartX::_ping:Boolean\t-\t" + fh + "\tMANUAL\t02\treviewed: the ping flag goes with the old lobby (test)" };
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=1 unused=0", ParityGate.Run(fin).Verdict, "MANUAL with a note");
            // the verdict line counts list errors
            LoadLists();
            var bad = ParityGate.Run(new ParityInput { R = new Dump().T("CoopPack", TMeta).Side(), C = new Dump().Side(), ROrigins = new[] { "CoopPack\tpack" },
                RulesLines = ruleLines.Concat(new[] { "pin-member\tEvil::Hash\t-\t-" }).ToArray(), HookHubApiLines = hubLines });
            TestContext.True(bad.Verdict.StartsWith("G-PARITY: FAIL ", StringComparison.Ordinal) && bad.Verdict.EndsWith(" errors=1", StringComparison.Ordinal), "verdict: " + bad.Verdict);
            // the round-4 rule kinds are parsed exactly
            TestContext.True(ParityRules.Parse(new[] { "find-pair\tA::B>typeof\tpart,bogus>type\tx" }, hubLines).Errors.Count == 1, "an unknown role is an error");
            TestContext.True(ParityRules.Parse(new[] { "name-prefix\tDeadCellsMultiplayerMod.\t-\tx" }, hubLines).Errors.Count == 1, "the prefix rule is gone");
        }

        // ================================================================ review round 5
        // HOOK: a computed install argument converts only as the listed designator of its slot's role; otherwise it stays the
        // same expression, constants included; an argument hunk takes the pair's class only inside what the check compared
        // (finding "changed constants inside a computed install argument are explained again"; R5-HOOK-1..5, h1, h2)
        public static void TestRound5HookComputedArguments(TestContext t)
        {
            const string H = "ldsfld Part::_harmony:HarmonyLib.Harmony", Flags = "ldsfld Part::Flags:System.Reflection.BindingFlags";
            const string GetMethodCall = "call System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags)";
            const string RUnpatch3 = "callvirt HarmonyLib.Harmony::Unpatch|Void(System.Reflection.MethodBase,HarmonyLib.HarmonyPatchType,String)";
            const string CUnpatch3 = "call TwinCells.Platform.HookHub::Unpatch|Void(TwinCells.Platform.ModuleId,HarmonyLib.Harmony,System.Reflection.MethodBase,HarmonyLib.HarmonyPatchType,String)";
            string[] h1(string flags, bool c) => (c ? new[] { "ldc.i4.2" } : new string[0]).Concat(new[] { H, "ldtoken NetNode", TypeOf, "ldstr \"TryConsumeMobRegistry\"", flags, GetMethodCall,
                "ldnull", "ldtoken P", TypeOf, "ldstr \"Post\"", Flags, GetMethodCall, HMCtorMI, "ldnull", "ldnull" }).Concat(c ? new[] { HubPatch } : new[] { HarmonyPatch, "pop" }).ToArray();
            Unexplained(M(With(h1("ldc.i4.s 20", false))), M(With(h1("ldc.i4.s 36", true))), P(2));                                                     // R5-HOOK-1, h1
            AllExplained(M(With(h1("ldc.i4.s 20", false))), M(With(h1("ldc.i4.s 20", true))), P(2));                                                    // R5-HOOK-1c
            string[] h2(string prio, bool c) => (c ? new[] { "ldc.i4.2" } : new string[0]).Concat(new[] { H, "ldloc.0", "ldnull", "ldtoken P", TypeOf, "ldstr \"Post\"", Flags, GetMethodCall, HMCtorMI,
                "dup", prio, HMPriority, "ldnull", "ldnull" }).Concat(c ? new[] { HubPatch } : new[] { HarmonyPatch, "pop" }).ToArray();
            Unexplained(M(With(h2("ldc.i4.0", false))), M(With(h2("ldc.i4 800", true))), P(2));                                                          // R5-HOOK-2, h2
            AllExplained(M(With(h2("ldc.i4.0", false))), M(With(h2("ldc.i4.0", true))), P(2));                                                          // R5-HOOK-2c
            string[] h3(string k, bool c) => (c ? new[] { "ldc.i4.2" } : new string[0]).Concat(new[] { H, k, "call PartWork::Target|System.Reflection.MethodBase(Int32)", "ldloc.0", "ldnull", "ldnull", "ldnull" })
                .Concat(c ? new[] { HubPatch } : new[] { HarmonyPatch, "pop" }).ToArray();
            Unexplained(M(With(h3("ldc.i4.1", false))), M(With(h3("ldc.i4.3", true))), P(2));                                                          // R5-HOOK-3
            AllExplained(M(With(h3("ldc.i4.1", false))), M(With(h3("ldc.i4.1", true))), P(2));                                                         // R5-HOOK-3c
            string[] h4(string k, bool c) => (c ? new[] { "ldc.i4.2" } : new string[0]).Concat(new[] { H, "ldsfld Part::_target:System.Reflection.MethodInfo", "ldc.i4.0", k, "call PartWork::Owner|String(Int32)" })
                .Concat(c ? new[] { CUnpatch3 } : new[] { RUnpatch3 }).ToArray();
            Unexplained(M(With(h4("ldc.i4.1", false))), M(With(h4("ldc.i4.5", true))), P(2));                                                          // R5-HOOK-4
            AllExplained(M(With(h4("ldc.i4.1", false))), M(With(h4("ldc.i4.1", true))), P(2));                                                         // R5-HOOK-4c
            const string Pick = "call PartWork::Pick|System.Reflection.MethodBase(System.Reflection.MethodInfo,System.Reflection.BindingFlags)";
            Unexplained(M(With(H, "ldloc.1", "ldc.i4.s 20", Pick, "ldloc.0", "ldnull", "ldnull", "ldnull", HarmonyPatch, "pop")),
                        M(With("ldc.i4.2", H, "ldloc.1", "ldc.i4.s 36", Pick, "ldloc.0", "ldnull", "ldnull", "ldnull", HubPatch)), P(2));                     // R5-HOOK-5
            // the build-legal designator form (p1b): the lookup's flags and type become HookHub.Method(typeof(T), name)
            string[] tR = { H, "ldtoken NetNode", TypeOf, "ldstr \"TryConsumeMobRegistry\"", "ldc.i4.s 20", GetMethodCall, "ldnull", "ldtoken P", TypeOf, "ldstr \"Post\"", "ldc.i4.s 40", GetMethodCall, HMCtorMI, "ldnull", "ldnull", HarmonyPatch, "pop" };
            string[] tC(string type, string name) => new[] { "ldc.i4.2", H, "ldtoken " + type, TypeOf, "ldstr \"" + name + "\"", Empty, HubMethod, "ldnull", "ldtoken P", TypeOf, "ldstr \"Post\"", "ldc.i4.m1", "ldnull", "ldnull", HubPostfix, "ldnull", "ldnull", HubPatch };
            AllExplained(M(With(tR)), M(With(tC("NetNode", "TryConsumeMobRegistry"))), P(2));                                                             // p1b control
            Unexplained(M(With(tR)), M(With(tC("NetNode", "TryConsumeMobRegistryX"))), P(2));                                                            // another name
            Unexplained(M(With(tR)), M(With(tC("NetNodeX", "TryConsumeMobRegistry"))), P(2));                                                            // another type
            // the event of a native add may become HookHub.Event only with the same type and name
            Unexplained(M(With("ldtoken Hooks", TypeOf, "ldstr \"onX\"", GetEvent, "ldnull", "ldloc.s 8", AddHandler)),
                        M(With("ldc.i4.2", "ldtoken Hooks", TypeOf, "ldstr \"onY\"", HubEvent, "ldloc.s 8", "ldnull", HubAddEvent)), P(2));
        }

        // GATE pairs the policy constants per gate member in order (finding R5-GATE-1)
        public static void TestRound5GatePolicyPerMember(TestContext t)
        {
            string[] gR = { "ldc.i4.2", "newobj CoopPackRuntime.PartGate::.ctor|Void(Int32)", "stsfld Part::_a:CoopPackRuntime.PartGate", "ldc.i4.3", "newobj CoopPackRuntime.PartGate::.ctor|Void(Int32)", "stsfld Part::_b:CoopPackRuntime.PartGate" };
            string[] gC(int a, int b) => new[] { "ldc.i4." + a, "newobj TwinCells.Platform.FaultGate::.ctor|Void(Int32)", "stsfld Part::_a:TwinCells.Platform.FaultGate", "ldc.i4." + b, "newobj TwinCells.Platform.FaultGate::.ctor|Void(Int32)", "stsfld Part::_b:TwinCells.Platform.FaultGate" };
            Unexplained(M(With(gR)), M(With(gC(3, 2))), GateCtx());                                                                                     // R5-GATE-1
            AllExplained(M(With(gR)), M(With(gC(2, 3))), GateCtx());                                                                                    // R5-GATE-1c
        }

        // COUNTER: the two-argument Hit passes the trailing numeric sub-slot.
        public static void TestCounterUsesTrailingSubSlot(TestContext t)
        {
            const string Key = "Part::Pre|Void(Part,Int32)";
            var cnt = MultiCounted(Key);
            Unexplained(MK(Key, "", "ldarg.0", RunC, "ret"), MK(Key, "", "ldc.i4.7", "ldarg.0", Hit2, "ldarg.0", RunC, "ret"), cnt);                         // R5-COUNTER-1
            Explained("COUNTER", MK(Key, "", "ldarg.0", RunC, "ret"), MK(Key, "", "ldc.i4.7", "ldarg.1", Hit2, "ldarg.0", RunC, "ret"), cnt);                // R5-COUNTER-1c
        }

        // ================================================================ review round 6
        // ENTRY: the entry's Initialize loses `override` (migration design 1.3: no ModBase, sealed, CS0549); finding en1c
        public static void TestRound6EntryOverride(TestContext t)
        {
            const string RInit = "flags=Public, Virtual, HideBySig;impl=IL;sig=20:Void();params=[];attrs=[];maxstack=8;initlocals=False";
            string CInit = RInit.Replace("Public, Virtual, HideBySig", "Public, HideBySig");
            TestContext.Equal("ENTRY", IlClassify.ClassifyMeta(RInit, CInit, null, true, out _), "override -> non-virtual");
            TestContext.Equal("ENTRY", IlClassify.ClassifyMeta(RInit, RInit.Replace("Public, Virtual, HideBySig", "Public, Final, Virtual, HideBySig, NewSlot"), null, true, out _), "override -> interface implementation");
            TestContext.True(IlClassify.ClassifyMeta(RInit, CInit, null, false, out _) == null, "not an entry-override method: the flags change is unexplained");
            TestContext.True(IlClassify.ClassifyMeta(RInit, RInit.Replace("Public, Virtual, HideBySig", "Public, Static, HideBySig"), null, true, out _) == null, "Virtual -> Static is not ENTRY");
            TestContext.True(IlClassify.ClassifyMeta(RInit, RInit.Replace("Public, Virtual, HideBySig", "Assembly, HideBySig"), null, true, out _) == null, "an access change is not ENTRY");
            TestContext.True(IlClassify.ClassifyMeta(RInit, CInit.Replace("sig=20:Void()", "sig=20:Boolean()"), null, true, out _) == null, "a signature change is not ENTRY");
            string[] body = { "ldarg.0", "call PartWork::Run|Void(Part)", "ret" };
            ClassContext Entry() { var c = new ClassContext(); c.EntryTypes.Add("CoopBossOutroFix"); return Ctx(c); }
            // en1c: through CompareMethod with the entry type and the entry-override row of parity-rules.tsv
            TestContext.Equal("explained", ParityGate.CompareMethod(MK("CoopBossOutroFix::Initialize|Void()", RInit, body), MK("CoopBossOutroFix::Initialize|Void()", CInit, body), null, Entry(), out _, out var m1), "en1c");
            TestContext.Equal("ENTRY", m1, "en1c metadata class");
            // another method of the entry type changes its flags: unexplained; Initialize of a type whose base did not change
            TestContext.Equal("unexplained", ParityGate.CompareMethod(MK("CoopBossOutroFix::Run|Void()", RInit, body), MK("CoopBossOutroFix::Run|Void()", CInit, body), null, Entry(), out _, out _), "another method");
            TestContext.Equal("unexplained", ParityGate.CompareMethod(MK("OtherType::Initialize|Void()", RInit, body), MK("OtherType::Initialize|Void()", CInit, body), null, Entry(), out _, out _), "not an ENTRY type");
        }

        // REFL pairs each access with the typed member in its position (finding r1-refl-swap, r3-refl-swap-same-shape)
        public static void TestRound6ReflMembersInOrder(TestContext t)
        {
            const string GetProp = "callvirt System.Type::GetProperty|System.Reflection.PropertyInfo(String,System.Reflection.BindingFlags)";
            const string PGet = "callvirt System.Reflection.PropertyInfo::GetValue|Object(Object)";
            string[] r = { "ldtoken CoopShrineFix", TypeOf, "ldstr \"Ready\"", "ldc.i4.s 24", GetProp, "ldnull", PGet, "unbox.any System.Boolean",
                           "ldtoken CoopShrineFix", TypeOf, "ldstr \"Disabled\"", "ldc.i4.s 24", GetProp, "ldnull", PGet, "unbox.any System.Boolean", "call PartWork::Both|Void(Boolean,Boolean)" };
            string[] c(string a, string b) => new[] { "call CoopShrineFix::get_" + a + "|Boolean()", "call CoopShrineFix::get_" + b + "|Boolean()", "call PartWork::Both|Void(Boolean,Boolean)" };
            AllExplained(M(With(r)), M(With(c("Ready", "Disabled"))), P(2));                                                                        // r1c
            Unexplained(M(With(r)), M(With(c("Disabled", "Ready"))), P(2));                                                                          // r1-refl-swap
            Unexplained(M(With(r)), M(With(c("Ready", "Ready"))), P(2));
        }

        // TARGET: a standalone typed lookup converts with its parameter types (findings t1c, t1, t2, t3)
        public static void TestRound6TargetTypedLookup(TestContext t)
        {
            const string GetMethod5 = "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags,System.Reflection.Binder,System.Type[],System.Reflection.ParameterModifier[])";
            string[] Types(params string[] ts) { var l = new List<string> { "ldc.i4." + ts.Length, "newarr System.Type" }; for (int i = 0; i < ts.Length; i++) l.AddRange(new[] { "dup", "ldc.i4." + i, "ldtoken " + ts[i], TypeOf, "stelem.ref" }); return l.ToArray(); }
            var r = M(With(new[] { "ldtoken NetNode", TypeOf, "ldstr \"TryHandleFastPathLine\"", "ldc.i4.s 52", "ldnull" }.Concat(Types("String", "System.Nullable`1<Int32>")).Concat(new[] { "ldnull", GetMethod5, "stloc.0" }).ToArray()));
            IlMethod C(string type, string name, string[] ts) => M(With(new[] { "ldtoken " + type, TypeOf, "ldstr \"" + name + "\"" }.Concat(ts.Length == 0 ? new[] { Empty } : Types(ts)).Concat(new[] { HubMethod, "stloc.0" }).ToArray()));
            AllExplained(r, C("NetNode", "TryHandleFastPathLine", new[] { "String", "System.Nullable`1<Int32>" }));                               // t1c
            Unexplained(r, C("NetNode", "TryHandleFastPathLine", new string[0]));                                                                    // t1: the parameter types dropped
            Unexplained(r, C("NetNode", "TryHandleFastPathLine", new[] { "System.Nullable`1<Int32>", "String" }));                                  // t2: swapped
            Unexplained(r, C("NetNode", "TryHandleFastPathLine", new[] { "String", "Int32" }));                                                    // t2: another type
            Unexplained(r, C("LobbySession", "TryHandleFastPathLine", new[] { "String", "System.Nullable`1<Int32>" }));                             // t3: another declaring type
        }

        // PIN/PROXYV: an equivalent placement of a removal is tried (finding p2c/p4c: the next statement starts with the
        // same typeof as the removed one)
        public static void TestRound6RemovalSlide(TestContext t)
        {
            const string Asm = "callvirt System.Type::get_Assembly|System.Reflection.Assembly()";
            const string Validate = "call DeadCameraProxyCompatibility::ValidateLoaded|Void(System.Reflection.Assembly)";
            const string Use = "call PartWork::Use|Void(System.Type)";
            var r = M("ldtoken Hero", TypeOf, Asm, Validate, "ldtoken Hero", TypeOf, Use, "ret");
            var c = M("ldtoken Hero", TypeOf, Use, "ret");
            Explained("PROXYV", r, c);                                                                                                               // p2c shape
            // the slide never relaxes a rule: a removal no class explains at any placement stays unexplained
            Unexplained(M("ldtoken Hero", TypeOf, Asm, "call PartWork::Other|Void(System.Reflection.Assembly)", "ldtoken Hero", TypeOf, Use, "ret"), c);
        }

        // ================================================================ review round 7
        const string AsmGetType2 = "callvirt System.Reflection.Assembly::GetType|System.Type(String,Boolean)";
        const string UseTypes = "call PartWork::Types|Void(System.Type,System.Type,System.Type)";

        // NAME pairs each removed lookup with the typeof in its position (finding "NAME accepts two typeof conversions with
        // their types swapped": BossOutroPatch.cs:270-271 n2/n2c, CoopBossTargetPatch.cs:108 n4/n4c; the two hunks merge)
        public static void TestRound7NamePairsInOrder(TestContext t)
        {
            const string Lobby = "DeadCellsMultiplayerMod.LobbySession", Boss = "DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", Ghost = "DeadCellsMultiplayerMod.GhostHero";
            string[] Look(string n, int loc) => new[] { "ldloc.0", "ldstr \"" + n + "\"", "ldc.i4.1", AsmGetType2, "stloc." + loc };
            string[] Tok(string n, int loc) => new[] { "ldtoken " + n, TypeOf, "stloc." + loc };
            string[] Uses = { "ldloc.1", "ldloc.2", "ldloc.3", UseTypes };
            var r = M(With(Look(Lobby, 1).Concat(Look(Boss, 2)).Concat(new[] { "ldnull", "stloc.3" }).Concat(Uses).ToArray()));
            AllExplained(r, M(With(Tok(Lobby, 1).Concat(Tok(Boss, 2)).Concat(new[] { "ldnull", "stloc.3" }).Concat(Uses).ToArray())));                // n2c
            Unexplained(r, M(With(Tok(Boss, 1).Concat(Tok(Lobby, 2)).Concat(new[] { "ldnull", "stloc.3" }).Concat(Uses).ToArray())));                  // n2: swapped
            // three statements with a kept typeof between them (CoopBossTargetPatch.cs:108, n3c/n4c shape)
            var r3 = M(With(Look(Ghost, 1).Concat(new[] { "ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, "stloc.2" }).Concat(Look(Lobby, 3)).Concat(Uses).ToArray()));
            AllExplained(r3, M(With(Tok(Ghost, 1).Concat(Tok("DeadCellsMultiplayerMod.ModEntry", 2)).Concat(Tok(Lobby, 3)).Concat(Uses).ToArray())));
            Unexplained(r3, M(With(Tok(Lobby, 1).Concat(Tok("DeadCellsMultiplayerMod.ModEntry", 2)).Concat(Tok(Ghost, 3)).Concat(Uses).ToArray())));  // n4: swapped
            // one merged hunk built by hand: two lookups, two typeofs, swapped -> unexplained; in order -> NAME
            var both = M(With("ldloc.0", "ldstr \"" + Lobby + "\"", "ldc.i4.1", AsmGetType2, "ldloc.0", "ldstr \"" + Boss + "\"", "ldc.i4.1", AsmGetType2, "ldnull", UseTypes));
            Explained("NAME", both, M(With("ldtoken " + Lobby, TypeOf, "ldtoken " + Boss, TypeOf, "ldnull", UseTypes)));
            Unexplained(both, M(With("ldtoken " + Boss, TypeOf, "ldtoken " + Lobby, TypeOf, "ldnull", UseTypes)));
        }

        // TARGET converts a standalone native-event lookup into HookHub.Event (finding "G-PARITY cannot explain the
        // native-event conversion of any SRC site": LobbyUi.cs:290 h10c, ShrineReplicaPatch.cs:252 h9c, their wrong-type
        // negatives h10/h9, and a wrong event name)
        public static void TestRound7NativeEventConversion(TestContext t)
        {
            const string GetEventF = "callvirt System.Type::GetEvent|System.Reflection.EventInfo(String,System.Reflection.BindingFlags)";
            const string Store = "stsfld Part::AttachEvent:System.Reflection.EventInfo";
            // h10c: typeof(dc.Hook_Boot).GetEvent("render") -> HookHub.Event(typeof(dc.Hook_Boot), "render")
            var r = M(With("ldtoken dc.Hook_Boot", TypeOf, "ldstr \"render\"", GetEvent, Store));
            Explained("TARGET", r, M(With("ldtoken dc.Hook_Boot", TypeOf, "ldstr \"render\"", HubEvent, Store)));
            Unexplained(r, M(With("ldtoken dc.Boot", TypeOf, "ldstr \"render\"", HubEvent, Store)));                                         // h10: another type
            Unexplained(r, M(With("ldtoken dc.Hook_Boot", TypeOf, "ldstr \"update\"", HubEvent, Store)));                                      // another event name
            Unexplained(r, M(With("ldtoken dc.Hook_Boot", TypeOf, "ldstr \"render\"", Empty, HubMethod, "pop", "ldnull", Store)));              // another kind
            // the BindingFlags of GetEvent(name, flags) go with the lookup (CoopReviveFix.cs:47, PadFixHooks.cs:258)
            AllExplained(M(With("ldtoken dc.Hook_Boot", TypeOf, "ldstr \"render\"", "ldc.i4.s 24", GetEventF, Store)), M(With("ldtoken dc.Hook_Boot", TypeOf, "ldstr \"render\"", HubEvent, Store)));
            // h9c: typeof(Level).Assembly.GetType("dc.pr.Hook_Level", true).GetEvent("attachMob") -> HookHub.Event(typeof(dc.pr.Hook_Level), "attachMob")
            string[] rs(string n) => new[] { "ldtoken dc.pr.Level", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "ldstr \"" + n + "\"", "ldc.i4.1", AsmGetType2, "ldstr \"attachMob\"", GetEvent, Store };
            string[] cs(string type) => new[] { "ldtoken " + type, TypeOf, "ldstr \"attachMob\"", HubEvent, Store };
            AllExplained(M(With(rs("dc.pr.Hook_Level"))), M(With(cs("dc.pr.Hook_Level"))));
            Unexplained(M(With(rs("dc.pr.Hook_Level"))), M(With(cs("dc.pr.Level"))));                                                         // h9: another type
            Unexplained(M(With(rs("dc.pr.Hook_Nothing"))), M(With(cs("dc.pr.Hook_Nothing"))));                                               // a name with no name-string row
            // a lookup the port keeps as it was stays: only HookHub.Event replaces GetEvent
            AllExplained(M(With(rs("dc.pr.Hook_Level"))), M(With("ldtoken dc.pr.Level", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "ldstr \"dc.pr.Hook_Level\"", "ldc.i4.1", AsmGetType2, "ldstr \"attachMob\"", HubEvent, Store)));
        }

        // ================================================================ M1 B3a
        // gap G-B3-1 (round-8 finding R8-1, SecretFamily.cs:66): a name lookup the C side keeps must be R's whole expression,
        // its receiver (the assembly searched) included; NamedTypeOf reads the R side only
        public static void TestB3NativeEventLookupReceiver(TestContext t)
        {
            const string Store = "stsfld Part::Ev:System.Reflection.EventInfo";
            const string GetAsm = "callvirt System.Type::get_Assembly|System.Reflection.Assembly()";
            const string TypeGetType2 = "call System.Type::GetType|System.Type(String,Boolean)";
            var r = M(With("ldtoken dc.pr.Game", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", AsmGetType2, "ldstr \"genSecretLevel\"", GetEvent, Store));
            // v8-e12c2: the lookup kept as it was -> explained
            AllExplained(r, M(With("ldtoken dc.pr.Game", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", AsmGetType2, "ldstr \"genSecretLevel\"", HubEvent, Store)));
            // the typeof conversion -> explained
            AllExplained(r, M(With("ldtoken dc.pr.Hook_Game", TypeOf, "ldstr \"genSecretLevel\"", HubEvent, Store)));
            // v8-e12x2: the kept lookup searches another assembly (TwinCells.dll) -> unexplained
            Unexplained(r, M(With("ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", AsmGetType2, "ldstr \"genSecretLevel\"", HubEvent, Store)));
            // the Type.GetType variant (the calling assembly and the core library only) -> unexplained
            Unexplained(r, M(With("ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", TypeGetType2, "ldstr \"genSecretLevel\"", HubEvent, Store)));
            // a kept lookup whose throwOnError changed -> unexplained
            Unexplained(r, M(With("ldtoken dc.pr.Game", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.0", AsmGetType2, "ldstr \"genSecretLevel\"", HubEvent, Store)));
            // and the same through HookHub.AddEvent's event argument (SameArgument role "event")
            const string AddEvH = "call TwinCells.Platform.HookHub::AddEvent|Void(TwinCells.Platform.ModuleId,System.Reflection.EventInfo,System.Delegate,System.Reflection.MethodBase)";
            const string AddEvR = "callvirt System.Reflection.EventInfo::AddEventHandler|Void(Object,System.Delegate)";
            string[] handler = { "ldnull", "ldftn Part::OnSecret|Void()", "newobj System.Action::.ctor|Void(Object,IntPtr)" };
            var ra = M(With(new[] { "ldtoken dc.pr.Game", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", AsmGetType2, "ldstr \"genSecretLevel\"", GetEvent, "ldnull" }.Concat(handler).Concat(new[] { AddEvR }).ToArray()));
            AllExplained(ra, M(With(new[] { "ldc.i4.2", "ldtoken dc.pr.Game", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", AsmGetType2, "ldstr \"genSecretLevel\"", HubEvent }.Concat(handler).Concat(new[] { "ldnull", AddEvH }).ToArray())));
            Unexplained(ra, M(With(new[] { "ldc.i4.2", "ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, GetAsm, "ldstr \"dc.pr.Hook_Game\"", "ldc.i4.1", AsmGetType2, "ldstr \"genSecretLevel\"", HubEvent }.Concat(handler).Concat(new[] { "ldnull", AddEvH }).ToArray())));
        }

        // gap G-B3-3 (finding R5-COUNTER-2): COUNTER keys the counted method with its signature; an overload is another method
        public static void TestB3CounterKeyHasTheSignature(TestContext t)
        {
            const string M1 = "flags=Private, Static, HideBySig;impl=IL;sig=00:Void();params=[];attrs=[];maxstack=8;initlocals=False";
            const string M1J = "flags=Private, Static, HideBySig;impl=72;sig=00:Void();params=[];attrs=[];maxstack=8;initlocals=False";
            const string M2 = "flags=Private, Static, HideBySig;impl=IL;sig=00:Void(Int32);params=[1:a:None];attrs=[];maxstack=8;initlocals=False";
            ParityInput Make(bool overload, bool hitOnOverload)
            {
                var r = new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Pre|Void()", M1, "ldarg.0", "pop", "ret");
                var c = new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Pre|Void()", M1J, "ldc.i4.1", Hit1, "ldarg.0", "pop", "ret");
                if (overload)
                {
                    r.Mt("DeadCameraPatch::Pre|Void(Int32)", M2, "ret");
                    c.Mt("DeadCameraPatch::Pre|Void(Int32)", M2.Replace("impl=IL", "impl=72"), hitOnOverload ? new[] { "ldc.i4.1", Hit1, "ret" } : new[] { "ret" });
                }
                var input = Input(r, c, "DeadCameraPatch");
                input.PatchMethodsLines = new[] { "1\t-\t02-DeadCamera\tprefix\tDeadCameraPatch::Pre\tX::Y()" };
                return input;
            }
            var ok = ParityGate.Run(Make(false, false));
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0", ok.Verdict, "the one counted method (" + string.Join(" / ", ok.Report) + ")");
            TestContext.True(!ParityGate.Run(Make(true, false)).Pass, "a counted name the type overloads resolves to no method (fail closed)");
            TestContext.True(!ParityGate.Run(Make(true, true)).Pass, "R5-COUNTER-2: a Hit at the entry of another overload is unexplained");
        }

        // gap G-B3-8: Harmony.ReversePatch(original, new HarmonyMethod(typeof(T).GetMethod(name, flags))) ->
        // HookHub.ReversePatch(ModuleId, original, HookHub.Method(typeof(T), name)) (HotPaths.cs:110)
        public static void TestB3ReversePatchPair(TestContext t)
        {
            const string Rev = "call HarmonyLib.Harmony::ReversePatch|System.Reflection.MethodInfo(System.Reflection.MethodBase,HarmonyLib.HarmonyMethod,System.Reflection.MethodInfo,System.Reflection.MethodInfo)";
            const string HubRev = "call TwinCells.Platform.HookHub::ReversePatch|System.Reflection.MethodInfo(TwinCells.Platform.ModuleId,System.Reflection.MethodBase,System.Reflection.MethodBase)";
            const string Hm = "newobj HarmonyLib.HarmonyMethod::.ctor|Void(System.Reflection.MethodInfo)";
            string[] R(string name, string second = "ldnull") => new[] { "ldloc.0", "ldtoken Part", TypeOf, "ldstr \"" + name + "\"", "ldc.i4.s 40", GetMethodBF, Hm, second, "ldnull", Rev, "stloc.1" };
            string[] C(string type, string name, string module = "ldc.i4.2") => new[] { module, "ldloc.0", "ldtoken " + type, TypeOf, "ldstr \"" + name + "\"", Empty, HubMethod, HubRev, "stloc.1" };
            var r = M(With(R("OriginalAffectStub")));
            AllExplained(r, M(With(C("Part", "OriginalAffectStub"))));
            Unexplained(r, M(With(C("PartWork", "OriginalAffectStub"))));                     // another stand-in type
            Unexplained(M(With(R("OriginalAffectStub"))), M(With(C("Part", "OtherStub"))));   // another stand-in (TARGET and the pair agree)
            Unexplained(M(With(R("OriginalAffectStub", "ldloc.2"))), M(With(C("Part", "OriginalAffectStub"))));   // a transpiler R passed has no HookHub form
            Unexplained(r, M(With(C("Part", "OriginalAffectStub", "ldc.i4.3"))), Ctx(new ClassContext { ModuleIdValue = 2 }));   // another module
            TestContext.True(RealRules().Extra("hook-install", "HarmonyLib.Harmony::ReversePatch") == "reverse" && RealRules().HubRole("TwinCells.Platform.HookHub::ReversePatch") == "reverse", "the reviewed rows");
        }

        // M1 B3c (gap G-B3-9): HookHub.Method(typeof(T), name, typeof(void)) names the parameterless overload; it pairs with
        // SRC's lookup by Type.EmptyTypes (InventorySlotPatch.cs:75 form), as the name-only designator does; other types do not
        public static void TestB3TypeofVoidPairsWithEmptyTypes(TestContext t)
        {
            const string GetMethod5 = "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags,System.Reflection.Binder,System.Type[],System.Reflection.ParameterModifier[])";
            string[] Arr(string tok) => new[] { "ldc.i4.1", "newarr System.Type", "dup", "ldc.i4.0", "ldtoken " + tok, TypeOf, "stelem.ref" };
            var r = M(With("ldtoken NetNode", TypeOf, "ldstr \"ClearRemoteRoomMarkers\"", "ldc.i4.s 60", "ldnull", "ldsfld System.Type::EmptyTypes:System.Type[]", "ldnull", GetMethod5, "stloc.0"));
            IlMethod C(params string[] types) => M(With(new[] { "ldtoken NetNode", TypeOf, "ldstr \"ClearRemoteRoomMarkers\"" }.Concat(types).Concat(new[] { HubMethod, "castclass System.Reflection.MethodInfo", "stloc.0" }).ToArray()));
            AllExplained(r, C(Arr("System.Void")));    // typeof(void): the parameterless overload
            AllExplained(r, C(Empty));                 // the name alone (unique name), as before B3c
            Unexplained(r, C(Arr("Int32")));           // another overload
            Unexplained(r, C("ldc.i4.2", "newarr System.Type", "dup", "ldc.i4.0", "ldtoken System.Void", TypeOf, "stelem.ref", "dup", "ldc.i4.1", "ldtoken Int32", TypeOf, "stelem.ref"));   // void next to another type
        }

        // gap G-B3-10: a PROXYV removal may put a listed status read (EnvironmentPins.FileMatches) where the verifier read was
        public static void TestB3ProxyvStatusRead(TestContext t)
        {
            const string Verify = "call CorpseRotationProxyCompatibility::IsValid|Boolean(System.Reflection.Assembly)";
            const string FileMatches = "call TwinCells.Startup.EnvironmentPins::FileMatches|Boolean(String)";
            const string Fail = "newobj System.InvalidOperationException::.ctor|Void(String)";
            var r = M(With("ldtoken Hero", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", Verify, "brtrue.s @8", "ldstr \"mismatch\"", Fail, "throw"));
            Explained("PROXYV", r, M(With("ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @6", "ldstr \"mismatch\"", Fail, "throw")));
            Unexplained(r, M(With("ldstr \"0Harmony.dll\"", "call TwinCells.Startup.EnvironmentPins::CheckHlboot|Boolean(String)", "brtrue.s @6", "ldstr \"mismatch\"", Fail, "throw")));   // not a status-read row
            Unexplained(M(With("call PartWork::Ok|Boolean()", "brtrue.s @5", "ldstr \"mismatch\"", Fail, "throw")),
                        M(With("ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @6", "ldstr \"mismatch\"", Fail, "throw")));   // no verifier removed
            TestContext.True(RealRules().Has("proxyv-added", "TwinCells.Startup.EnvironmentPins::FileMatches"), "the reviewed row");
        }

        // M1 B3 fixes round 2 (verifier findings "D-M1-08's FileMatches conversion of a part's DCCM-file pin check is
        // unexplained by G-PARITY" and "PIN accepts deleting a DCCM-file pin check"): the IL of the verifier's end-to-end
        // mutants r2-fm-ds-real (DeathSoundPatch.cs:155) and of BossOutroPatch.cs:205 with its IsNullOrEmpty guard kept
        public static void TestB3R2FilePinConversion(TestContext t)
        {
            const string FileMatches = "call TwinCells.Startup.EnvironmentPins::FileMatches|Boolean(String)";
            const string Fail = "newobj System.InvalidOperationException::.ctor|Void(String)";
            const string StrNe = "call System.String::op_Inequality|Boolean(String,String)";
            const string Msg = "ldstr \"Pinned HarmonyX 2.16.1 file changed\"";
            string[] loc = { "ldtoken HarmonyLib.Harmony", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "callvirt System.Reflection.Assembly::get_Location|String()" };
            // DeathSoundPatch.Bind: if(Hash(typeof(Harmony).Assembly.Location)!=HarmonyPin)throw ...
            IlMethod Ds(string hex) => M(loc.Concat(new[] { "call DeathSoundPatch::Hash|String(String)", "ldstr \"" + hex + "\"", StrNe, "brfalse.s @11", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            IlMethod Conv(string file, string branch) => M(With("ldstr \"" + file + "\"", FileMatches, branch + " @6", Msg, Fail, "throw"));
            Explained("PIN", Ds(HarmonyHex), Conv("0Harmony.dll", "brtrue.s"));                         // r2-fm-ds-real: the conversion
            Unexplained(Ds(HarmonyHex), Conv("HashlinkSharp.dll", "brtrue.s"));                          // r2-fm-ds-real-wrongfile: another file
            Unexplained(Ds(HarmonyHex), Conv("0harmony.dll", "brtrue.s"));                               // the file name is the row's, exactly
            Unexplained(Ds(HarmonyHex), Conv("0Harmony.dll", "brfalse.s"));                              // the condition inverted
            Unexplained(Ds(Hex64), Conv("0Harmony.dll", "brtrue.s"));                                    // the removed pin is no DCCM file pin
            Unexplained(Ds(HarmonyHex), M(Tail));                                                        // r2-pindel-ds: the check deleted (D-M1-08 keeps it)
            Unexplained(Ds(HarmonyHex), M(With("ldstr \"0Harmony.dll\"", FileMatches, "pop", Msg, Fail, "throw")));   // the result decides nothing
            Explained("PIN", Ds(Hex64), M(Tail));                                                        // another pin's check: PIN deletes it as before
            // an op_Equality check (Hash(L)==Pin skips the throw): its brtrue is kept by the alignment and FileMatches decides
            // it; the inverted conversion's brfalse is a new branch whose polarity differs
            IlMethod DsEq(string hex) => M(loc.Concat(new[] { "call DeathSoundPatch::Hash|String(String)", "ldstr \"" + hex + "\"", "call System.String::op_Equality|Boolean(String,String)", "brtrue.s @11", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            Explained("PIN", DsEq(HarmonyHex), Conv("0Harmony.dll", "brtrue.s"));
            Unexplained(DsEq(HarmonyHex), Conv("0Harmony.dll", "brfalse.s"));
            // BossOutroPatch.VerifyFiles: if(string.IsNullOrEmpty(L)||Hash(L)!=HarmonyPin)throw ...; the guard stays, only the
            // hash comparison becomes FileMatches (D-M1-08: the check site and its reaction stay)
            const string Empty = "call System.String::IsNullOrEmpty|Boolean(String)";
            const string BoMsg = "ldstr \"CoopBossOutroFix requires the pinned HarmonyX build\"";
            var bo = M(loc.Concat(new[] { Empty, "brtrue.s @14" }).Concat(loc).Concat(new[] { "call BossOutroPatch::Hash|String(String)", "ldstr \"" + HarmonyHex + "\"", StrNe, "brfalse.s @17", BoMsg, Fail, "throw" }).Concat(Tail).ToArray());
            Explained("PIN", bo, M(loc.Concat(new[] { Empty, "brtrue.s @9", "ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @12", BoMsg, Fail, "throw" }).Concat(Tail).ToArray()));
            Unexplained(bo, M(loc.Concat(new[] { Empty, "brtrue.s @9", "ldstr \"0Harmony.dll\"", FileMatches, "brfalse.s @12", BoMsg, Fail, "throw" }).Concat(Tail).ToArray()));   // inverted
            Unexplained(bo, M(loc.Concat(new[] { Empty, "brfalse.s @9", BoMsg, Fail, "throw" }).Concat(Tail).ToArray()));                                                    // only the pin disjunct deleted
            // M1 B6a (gap G3-B6-1, B3 round-3 finding R3-F2): the two CheckFilePin conditions no other test exercised. The
            // conversion adds nothing but its file name, FileMatches and one brtrue/brfalse on the result: an added br over the
            // kept reaction (the verifier's vr3 pair, plant m6) is no conversion; and the FileMatches branch goes where the
            // removed comparison's branch went: a branch to another kept place (here the method's ret, skipping the kept
            // ldarg.0/call PartWork::Run; stack-valid) is no conversion either (the condition plant m5 removes; the general
            // branch rules reject these pairs first)
            Unexplained(Ds(HarmonyHex), M(With("ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @7", "br.s @7", Msg, Fail, "throw")));   // an extra br skips the kept reaction
            Unexplained(Ds(HarmonyHex), M(With("ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @8", Msg, Fail, "throw")));             // the branch goes to another kept place
            // a base pin check (String.Equals, brfalse to the reaction) before the converted one is deleted (PIN), so a removed
            // branch did go to the kept reaction and the general rule "added branch to no place a removed branch went to" cannot
            // see the second pair; the FileMatches branch must still go where the removed Harmony comparison's branch went, after
            // the reaction. The reverse general rule ("removed branch to no place an added branch goes to") rejects it before
            // CheckFilePin's place rule, so plant m5 stays NOT CAUGHT here too (equivalent at unit level, INFERRED; engineering review
            // B6a). (With an op_Inequality/brtrue base check the alignment pairs the two brtrue and the conversion is a "matched
            // branch targets another place" false reject: gap G3-B9-1.)
            string[] basePin = { "ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "callvirt System.Reflection.Assembly::get_Location|String()",
                                 "call DeathSoundPatch::Hash|String(String)", "ldstr \"" + Hex64 + "\"", "call System.String::Equals|Boolean(String,String)", "brfalse.s @16" };
            var dsBase = M(basePin.Concat(loc).Concat(new[] { "call DeathSoundPatch::Hash|String(String)", "ldstr \"" + HarmonyHex + "\"", StrNe, "brfalse.s @19", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            Explained("PIN", dsBase, Conv("0Harmony.dll", "brtrue.s"));                                                                  // the base check deleted, the Harmony check converted
            Unexplained(dsBase, M(With("ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @3", Msg, Fail, "throw")));                       // the FileMatches branch goes into the reaction
            var r = RealRules();
            TestContext.True(r.Extra("pin-file", "0Harmony.dll") == "70E76478" && r.Extra("pin-file", "HashlinkSharp.dll") == "207FC8DD" && r.Extra("pin-file", "ModCore.Common.dll") == "0BCB0F33" &&
                             r.Has("pin-file-added", "TwinCells.Startup.EnvironmentPins::FileMatches") && r.All("pin-file").Count() == 3, "the reviewed pin-file rows (EnvironmentPins.PinnedFiles)");
        }

        // M1 B9b (gap G3-B9-1, B3 round-3 finding R3-F1): the realistic part-25 port of DeathSoundPatch::Bind, the IL of R-opt
        // (SRC DeathSoundPatch.cs:150-155) and of the port (the verifier's mutant rc3-fm-ds-full): the base check (its `||`
        // brtrue to the throw) and the hlboot check are deleted, the Harmony check becomes EnvironmentPins.FileMatches. The LCS
        // paired the base check's brtrue with the brtrue on FileMatches (another place: "a matched branch targets another
        // place", unexplained). IlDiff now leaves such a pair of conditional branches unmatched, so PIN and CheckFilePin judge
        // the whole removal; a moved branch and every changed conversion stay unexplained.
        public static void TestB9bFilePinRealign(TestContext t)
        {
            const string FileMatches = "call TwinCells.Startup.EnvironmentPins::FileMatches|Boolean(String)";
            const string Fail = "newobj System.InvalidOperationException::.ctor|Void(String)";
            const string StrNe = "call System.String::op_Inequality|Boolean(String,String)";
            const string Msg = "ldstr \"Pinned HarmonyX 2.16.1 file changed\"";
            const string Hash = "call DeathSoundPatch::Hash|String(String)";
            const string Asm = "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", Loc = "callvirt System.Reflection.Assembly::get_Location|String()";
            string[] full =
            {
                "ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, Asm, "stloc.0",                                                   // 0-3   var baseAssembly
                "ldloc.0", "callvirt System.Reflection.Assembly::GetName|System.Reflection.AssemblyName()",                           // 4-5
                "callvirt System.Reflection.AssemblyName::get_Version|System.Version()", "ldc.i4.0", "ldc.i4.5", "ldc.i4.1", "ldc.i4.0", // 6-10
                "newobj System.Version::.ctor|Void(Int32,Int32,Int32,Int32)", "call System.Version::op_Inequality|Boolean(System.Version,System.Version)",
                "brtrue.s @20",                                                                                                       // 13    the `||`
                "ldloc.0", Loc, Hash, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @23",                                              // 14-19 base pin
                "ldstr \"CoopDeathSoundFix requires the exact community 0.5.1 release (378BE6B0)\"", Fail, "throw",                   // 20-22
                "ldtoken dc.en.Mob", TypeOf, Asm, Loc, "call System.IO.Path::GetDirectoryName|String(String)", "ldstr \"hlboot.dat\"",  // 23-28
                "call System.IO.Path::Combine|String(String,String)", Hash, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @37",         // 29-33
                "ldstr \"CoopDeathSoundFix requires the exact native 35.13.5 game (hlboot A37869A3)\"", Fail, "throw",                 // 34-36
                "ldtoken HarmonyLib.Harmony", TypeOf, Asm, Loc, Hash, "ldstr \"" + HarmonyHex + "\"", StrNe, "brfalse.s @48", Msg, Fail, "throw", // 37-47
            };
            var r = M(full.Concat(Tail).ToArray());
            IlMethod Conv(string file, string branch, int target = 6, string msg = Msg) => M(With("ldstr \"" + file + "\"", FileMatches, branch + " @" + target, msg, Fail, "throw"));
            AllExplained(r, Conv("0Harmony.dll", "brtrue.s"));                                                                  // rc3-fm-ds-full: explained now
            TestContext.True(Diff(r, Conv("0Harmony.dll", "brtrue.s")).All(h => h.Kind == "body" && h.Class == "PIN"), "every hunk is a PIN body hunk (no branch hunk)");
            Unexplained(r, Conv("HashlinkSharp.dll", "brtrue.s"));                                                              // another file
            Unexplained(r, Conv("0Harmony.dll", "brfalse.s"));                                                                  // the condition inverted
            Unexplained(r, Conv("0Harmony.dll", "brtrue.s", 3));                                                                // the FileMatches branch into the reaction
            Unexplained(r, Conv("0Harmony.dll", "brtrue.s", msg: "ldstr \"HarmonyX file pin failed\""));                       // another reaction text
            Unexplained(r, M(With("ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @4", "ret", "ret")));                        // rc3-fm-ds-full-empty-like: no throw
            Unexplained(r, M(Tail));                                                                                            // the Harmony check deleted too (D-M1-08)
            // the same removals with the Harmony check moved to its constant are no conversion of this form either (the hex
            // literal goes without a FileMatches call or a PINMOVE constant)
            Unexplained(r, M(With("ldstr \"0Harmony.dll\"", "pop", Msg, Fail, "throw")));
            // a kept conditional branch whose target moved stays unexplained: alone (a hunk of neutral branches only) ...
            Unexplained(M("ldarg.1", "brtrue.s @4", "ldarg.0", RunC, "ret"), M("ldarg.1", "brtrue.s @2", "ldarg.0", RunC, "ret"));
            // ... and next to an explained PIN removal (the removed branch left the hunk for a place no added branch goes to)
            string[] pin = { "ldsfld Part::PinPath:String", "call CoopPackRuntime.PackPins::Sha256|String(String)", "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @9",
                             "ldstr \"GameProxy pin mismatch\"", Fail, "throw" };
            Explained("PIN", M(new[] { "ldarg.1" }.Concat(pin).Concat(new[] { "brtrue.s @12", "ldarg.0", RunC, "ret" }).ToArray()), M("ldarg.1", "brtrue.s @4", "ldarg.0", RunC, "ret"));
            Unexplained(M(new[] { "ldarg.1" }.Concat(pin).Concat(new[] { "brtrue.s @12", "ldarg.0", RunC, "ret" }).ToArray()), M("ldarg.1", "brtrue.s @2", "ldarg.0", RunC, "ret"));
            // part 09's second shape (engineering review G6-P-8, ChainCache.cs:133): the Harmony check keeps SRC's IsNullOrEmpty guard
            // (`if(IsNullOrEmpty(L)||Hash(L)!=Pin)throw`), whose brtrue the LCS had paired with the brtrue on FileMatches, leaving the
            // guard's own brtrue of C over; after the unpairing the guard's two brtrue (same text, same anchored target) are paired again
            const string Empty = "call System.String::IsNullOrEmpty|Boolean(String)", BoMsg = "ldstr \"CoopBossOutroFix requires the pinned HarmonyX build\"";
            string[] hm = { "ldtoken HarmonyLib.Harmony", TypeOf, Asm, Loc };
            var guarded = M(full.Take(23).Concat(hm).Concat(new[] { Empty, "brtrue.s @37" }).Concat(hm)                          // 0-22 base and hlboot-less head, 23-28 guard
                .Concat(new[] { Hash, "ldstr \"" + HarmonyHex + "\"", StrNe, "brfalse.s @40", BoMsg, Fail, "throw" }).Concat(Tail).ToArray());   // 29-39
            IlMethod G(string guardBranch, string fmBranch) => M(hm.Concat(new[] { Empty, guardBranch, "ldstr \"0Harmony.dll\"", FileMatches, fmBranch, BoMsg, Fail, "throw" }).Concat(Tail).ToArray());
            AllExplained(guarded, G("brtrue.s @9", "brtrue.s @12"));                                                          // the base check deleted, the guard kept, the pin converted
            TestContext.True(Diff(guarded, G("brtrue.s @9", "brtrue.s @12")).All(h => h.Kind == "body" && h.Class == "PIN"), "every hunk is a PIN body hunk (the guard's brtrue paired again)");
            Unexplained(guarded, G("brtrue.s @12", "brtrue.s @12"));                                                          // the guard skips the reaction now
            Unexplained(guarded, G("brtrue.s @9", "brfalse.s @12"));                                                          // the conversion inverted
            Unexplained(guarded, G("brfalse.s @9", "brtrue.s @12"));                                                          // the guard inverted
            // the verifier's case rc3-fm-ds-full2: the HaxeProxy check after the converted one is deleted too (SRC
            // DeathSoundPatch.cs:156). The matched suffix pairs the HaxeProxy check's `newobj; throw` with the converted check's,
            // so the removed comparison's brfalse first anchors inside the deletion; SlideHunks moves the HaxeProxy removal to its
            // own statement, and since B9b the converted hunk is classified again under the moved alignment (it kept its stale
            // "jumps to another place" before)
            string[] haxe = { "ldtoken HaxeProxy.Runtime.HaxeProxyBase", TypeOf, Asm, Loc, Hash, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @59",
                              "ldstr \"Pinned HaxeProxy file changed\"", Fail, "throw" };                                                // 48-58
            var full2 = M(full.Concat(haxe).Concat(Tail).ToArray());
            var cx = new ClassContext();
            var h2 = Diff(full2, Conv("0Harmony.dll", "brtrue.s"), cx);
            TestContext.True(h2.Count == 2 && h2.All(h => h.Kind == "body" && h.Class == "PIN") && cx.Diff.Slides == 1 && cx.Diff.SlidesRefused == 0,
                             "rc3-fm-ds-full2: two PIN hunks after one kept move, got " + Classes(h2) + " slides=" + cx.Diff.Slides + " (" + string.Join(" | ", h2.Where(x => x.Class == null).Select(x => x.Why)) + ")");
            Unexplained(full2, Conv("0Harmony.dll", "brfalse.s"));                                                              // the condition inverted
            Unexplained(full2, Conv("0Harmony.dll", "brtrue.s", 3));                                                            // into the reaction
            Unexplained(full2, Conv("HashlinkSharp.dll", "brtrue.s"));                                                          // another file
            Unexplained(full2, Conv("0Harmony.dll", "brtrue.s", msg: "ldstr \"Pinned HaxeProxy file changed\""));              // the other check's reaction text
            Unexplained(M(full.Concat(haxe).Concat(new[] { "ldarg.1", "pop" }).Concat(Tail).ToArray()), Conv("0Harmony.dll", "brtrue.s"));   // kept code dropped after the removal
        }

        // M1 B9b (gap G6-P-8, part 09's ChainCache::Install, ChainCache.cs:133): the method's earliest alignment uses the locals
        // inconsistently, so IlDiff takes the latest-match alignment (B5b), which pairs SRC's kept IsNullOrEmpty guard brtrue
        // with the LAST brtrue of C, the one on EnvironmentPins.FileMatches. The unpairing leaves both unmatched (another
        // place), and the re-pairing matches the guard's two brtrue again (same text, same anchored target), so PIN and
        // CheckFilePin judge the conversion alone. The head is TestB5bLateAlignment's (a deleted pin check whose typeof equals
        // the kept statement's after it).
        public static void TestB9bRepairAfterLateAlignment(TestContext t)
        {
            const string Sha = "call CoopPackRuntime.PackPins::Sha256|String(String)", StrNe = "call System.String::op_Inequality|Boolean(String,String)";
            const string Use = "call PartWork::UseT|Void(System.Type,String)", Fail = "newobj System.InvalidOperationException::.ctor|Void(String)";
            const string Asm = "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", Loc = "callvirt System.Reflection.Assembly::get_Location|String()";
            const string Empty = "call System.String::IsNullOrEmpty|Boolean(String)", FileMatches = "call TwinCells.Startup.EnvironmentPins::FileMatches|Boolean(String)";
            const string Msg = "ldstr \"CoopLoadFix hook chain cache requires the exact Harmony of DCCM 35.13.5\"";
            string[] pin = { "ldtoken ModEntry", TypeOf, Asm, "stloc.0", "ldloc.0", Loc, Sha, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @15", "ldstr \"GameProxy pin mismatch\"", Fail, "throw" };   // 2-14
            string[] kept(int l) => new[] { "ldtoken ModEntry", TypeOf, "stloc." + l, "ldloc." + l, "ldstr \"a\"", Use, "ldloc." + l, "ldstr \"b\"", Use };
            string[] hm = { "ldtoken HarmonyLib.Harmony", TypeOf, Asm, Loc };
            // R: 0-1 prefix, 2-14 pin, 15-23 kept, 24-27 hm, 28-29 guard, 30-37 the Harmony pin check, 38-40 reaction, 41-43 Tail
            var r = M(new[] { "ldarg.0", "pop" }.Concat(pin).Concat(kept(1)).Concat(hm).Concat(new[] { Empty, "brtrue.s @38" }).Concat(hm)
                .Concat(new[] { Sha, "ldstr \"" + HarmonyHex + "\"", StrNe, "brfalse.s @41", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            // C: 0-1 prefix, 2-10 kept, 11-14 hm, 15-16 guard, 17-19 the conversion, 20-22 reaction, 23-25 Tail
            IlMethod C(string guardBranch, string fmBranch) => M(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(hm)
                .Concat(new[] { Empty, guardBranch, "ldstr \"0Harmony.dll\"", FileMatches, fmBranch, Msg, Fail, "throw" }).Concat(Tail).ToArray());
            var d = IlDiff.Diff(r, C("brtrue.s @20", "brtrue.s @23"));
            TestContext.True(d.LateAlignment && d.UnpairedBranches == 1 && d.RepairedBranches == 1 && d.MapR[29] == 16, "the late alignment's guard/FileMatches pair is unpaired and the guard pair matched again (late=" + d.LateAlignment + " unpaired=" + d.UnpairedBranches + " repaired=" + d.RepairedBranches + ")");
            var h = Diff(r, C("brtrue.s @20", "brtrue.s @23"));
            TestContext.True(h.Count == 2 && h.All(x => x.Kind == "body" && x.Class == "PIN"), "the deleted pin and the conversion are PIN body hunks, got " + Classes(h) + " (" + string.Join(" | ", h.Where(x => x.Class == null).Select(x => x.Why)) + ")");
            Unexplained(r, C("brtrue.s @23", "brtrue.s @23"));                                                                 // the guard skips the reaction now
            Unexplained(r, C("brtrue.s @20", "brfalse.s @23"));                                                                // the conversion inverted
            Unexplained(r, C("brfalse.s @20", "brtrue.s @23"));                                                                // the guard inverted
            Unexplained(r, C("brtrue.s @20", "brtrue.s @20"));                                                                 // the FileMatches branch into the reaction
            // M1 B9 fixes round 1 (verifier finding "B9b's IlDiff branch unpairing lets PIN/CheckFilePin explain a dropped
            // IsNullOrEmpty guard", checklist K4): part 09's real shape reads the Location through a local (ChainCache.cs:132-133,
            // `var harmonyAssembly=typeof(Harmony).Assembly; if(string.IsNullOrEmpty(harmonyAssembly.Location)||...)`), so the
            // guard's `ldloc` shares its local with the removed Sha256 call's and PIN's ties took a dropped guard along (the B8
            // engine kept the guard's brtrue paired with the FileMatches brtrue: a "branch" hunk). The guard kept is the
            // conversion; the guard deleted (the drop of plant p09-nullguard-drop) loses a condition of the converted check
            string[] hmL(int l) => new[] { "ldtoken HarmonyLib.Harmony", TypeOf, Asm, "stloc." + l };
            // R: 0-1 prefix, 2-14 pin, 15-23 kept, 24-27 the local, 28-31 guard, 32-37 the Harmony pin check, 38-40 reaction, 41-43 Tail
            var rl = M(new[] { "ldarg.0", "pop" }.Concat(pin).Concat(kept(1)).Concat(hmL(2)).Concat(new[] { "ldloc.2", Loc, Empty, "brtrue.s @38" })
                .Concat(new[] { "ldloc.2", Loc, Sha, "ldstr \"" + HarmonyHex + "\"", StrNe, "brfalse.s @41", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            // C: 0-1 prefix, 2-10 kept, 11-14 the local, 15-18 guard, 19-21 the conversion, 22-24 reaction, 25-27 Tail
            var cl = M(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(hmL(1)).Concat(new[] { "ldloc.1", Loc, Empty, "brtrue.s @22" })
                .Concat(new[] { "ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @25", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            var hl = Diff(rl, cl);
            TestContext.True(hl.Count > 0 && hl.All(x => x.Kind == "body" && x.Class == "PIN"), "the local-operand guard kept: every hunk PIN, got " + Classes(hl) + " (" + string.Join(" | ", hl.Where(x => x.Class == null).Select(x => x.Why)) + ")");
            // C without the guard: 0-1 prefix, 2-10 kept, 11-14 the local, 15-17 the conversion, 18-20 reaction, 21-23 Tail
            var dropped = M(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(hmL(1))
                .Concat(new[] { "ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @21", Msg, Fail, "throw" }).Concat(Tail).ToArray());
            var hd = Diff(rl, dropped);
            TestContext.True(hd.Any(x => x.Class == null && x.Why != null && x.Why.Contains("the converted check loses a condition (checklist K4: its IsNullOrEmpty guard stays)")),
                             "the local-operand guard deleted: CheckFilePin names the lost condition, got " + Classes(hd) + " (" + string.Join(" | ", hd.Where(x => x.Class == null).Select(x => x.Why)) + ")");
            // the same drop in the typeof-operand form (part 21's BossOutroPatch.cs:205 shape) stays refused, and a guard
            // conjunct (`!IsNullOrEmpty(L) && ...`, brfalse past the reaction) is no conversion either
            Unexplained(r, M(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(new[] { "ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @17", Msg, Fail, "throw" }).Concat(Tail).ToArray()));
            Unexplained(rl, M(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(hmL(1)).Concat(new[] { "ldloc.1", Loc, Empty, "brtrue.s @25" })
                .Concat(new[] { "ldstr \"0Harmony.dll\"", FileMatches, "brtrue.s @25", Msg, Fail, "throw" }).Concat(Tail).ToArray()));
        }

        // M1 B9 fixes round 1 (verifier finding "B9b's conditional-branch unpairing lets a class hunk explain two kept branches
        // whose targets are swapped", the gates lens's probe TestVbProbeSwappedBranchesInClassHunk): a NAME conversion with a kept
        // brtrue before it and a kept brfalse after it. The pairs anchor apart, so IlDiff leaves them unmatched and they join the
        // NAME hunk; BranchTargets compares the sets of places, which a swap of the two targets passes. KeptBranchPairs pairs
        // them in order (NeutralRule's pairing) and requires each pair to go to the same place.
        public static void TestB9FixKeptBranchPairs(TestContext t)
        {
            var r = M("ldarg.1", "brtrue.s @10", "ldtoken DeadCellsMultiplayerMod.ModEntry", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()",
                "ldstr \"DeadCellsMultiplayerMod.Ghost.KingWeaponSupport\"", "callvirt System.Reflection.Assembly::GetType|System.Type(String)", "brfalse.s @12", "ldarg.0", RunC, "ldarg.0", Other, "ret");
            IlMethod C(int x, int y) => M("ldarg.1", "brtrue.s @" + x, "ldtoken DeadCellsMultiplayerMod.Ghost.KingWeaponSupport", TypeOf, "brfalse.s @" + y, "ldarg.0", RunC, "ldarg.0", Other, "ret");
            var good = Diff(r, C(7, 9));
            TestContext.True(good.Count > 0 && good.All(h => h.Class != null), "control: the NAME conversion with both branches kept is explained, got " + Classes(good) + " (" + string.Join(" | ", good.Where(h => h.Class == null).Select(h => h.Why)) + ")");
            Unexplained(r, C(9, 9));   // one retarget: brtrue moved to the brfalse target
            Unexplained(r, C(7, 7));   // one retarget: brfalse moved to the brtrue target
            // the swap: KeptBranchPairs refuses the merged NAME hunk, so the merge is not kept and the two hunks stay unexplained
            // (the B9b engine explained the merged hunk as NAME)
            var swapped = Diff(r, C(9, 7));
            TestContext.True(swapped.Any(h => h.Class == null),
                             "swap: the brtrue and brfalse targets swapped stay unexplained, got " + Classes(swapped) + " (" + string.Join(" | ", swapped.Where(h => h.Class == null).Select(h => h.Why)) + ")");
            var cs = C(9, 7);
            var merged = new Hunk { RStart = 1, REnd = 8, CStart = 1, CEnd = 5 };
            merged.Removed.AddRange(r.Body.Skip(1).Take(7)); merged.Added.AddRange(cs.Body.Skip(1).Take(4));
            var cx = Ctx(); cx.R = r; cx.C = cs; cx.Diff = IlDiff.Diff(r, cs);
            TestContext.True((IlClassify.KeptBranchPairs(merged, cx) ?? "").Contains("(in order) jump to different places"), "KeptBranchPairs names the swapped pair of the merged hunk R[1..8) C[1..5)");
        }

        // TARGET: the (MethodInfo) cast of a target designator held in a MethodInfo variable (finding t6c/t7c,
        // DeadCameraPatch.cs:62, CorpseRotationPatch.cs:63)
        public static void TestRound7TargetDesignatorCast(TestContext t)
        {
            const string GetMethod5 = "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags,System.Reflection.Binder,System.Type[],System.Reflection.ParameterModifier[])";
            string[] Bool = { "ldc.i4.1", "newarr System.Type", "dup", "ldc.i4.0", "ldtoken Boolean", TypeOf, "stelem.ref" };
            var r = M(With(new[] { "ldtoken DeadBase", TypeOf, "ldstr \"EnsureViewportTracksHero\"", "ldc.i4.s 54", "ldnull" }.Concat(Bool).Concat(new[] { "ldnull", GetMethod5, "stloc.0" }).ToArray()));
            IlMethod C(params string[] tail) => M(With(new[] { "ldtoken DeadBase", TypeOf, "ldstr \"EnsureViewportTracksHero\"" }.Concat(Bool).Concat(new[] { HubMethod }).Concat(tail).ToArray()));
            AllExplained(r, C("castclass System.Reflection.MethodInfo", "stloc.0"));                                                          // t6c
            AllExplained(r, C("isinst System.Reflection.MethodInfo", "stloc.0"));
            Unexplained(r, C("castclass System.Reflection.ConstructorInfo", "stloc.0"));                                                      // the cast names another member kind
            Unexplained(M(With(new[] { "ldtoken DeadBase", TypeOf, "ldstr \"EnsureViewportTracksHero\"", "ldc.i4.s 54", "ldnull", "ldnull", "ldnull", GetMethod5, "stloc.0" })),
                        C("castclass System.Reflection.MethodInfo", "stloc.0"));                                                               // t6: the parameter types differ
            // a cast whose operand is not the designator is no TARGET support
            var r2 = M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", "ldc.i4.s 60", GetMethodBF, "stloc.0", "ldarg.1", "stloc.1"));
            Unexplained(r2, M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", Empty, HubMethod, "castclass System.Reflection.MethodInfo", "stloc.0", "ldarg.1", "castclass System.Reflection.MethodInfo", "stloc.1")));
            AllExplained(r2, M(With("ldtoken NetNode", TypeOf, "ldstr \"HandleLine\"", Empty, HubMethod, "castclass System.Reflection.MethodInfo", "stloc.0", "ldarg.1", "stloc.1")));
        }

        // PIN removes `Path.GetDirectoryName(..) ?? ""` with the hlboot pin (finding p6c/p7c, CoopBossTargetPatch.cs:105,
        // CoopPadFix.cs:56); the idiom on a value PIN does not own stays unexplained
        public static void TestRound7PinNullCoalescing(TestContext t)
        {
            const string Sha = "call CoopPackRuntime.PackPins::Sha256|String(String)", StrNe = "call System.String::op_Inequality|Boolean(String,String)";
            const string Dir = "call System.IO.Path::GetDirectoryName|String(String)", Comb = "call System.IO.Path::Combine|String(String,String)";
            string[] pin(params string[] input) => input.Concat(new[] { Dir, "dup", "brtrue.s @" + (input.Length + 5), "pop", "ldstr \"\"", "ldstr \"hlboot.dat\"", Comb, Sha, "ldstr \"" + Hex64 + "\"", StrNe,
                "brfalse.s @" + (input.Length + 14), "ldstr \"GameProxy pin mismatch\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw" }).ToArray();
            var own = pin("ldtoken Hero", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "callvirt System.Reflection.Assembly::get_Location|String()");
            Explained("PIN", M(own.Concat(new[] { "ldarg.0", RunC, "ret" }).ToArray()), M("ldarg.0", RunC, "ret"));                         // p6c
            // p7c (CoopPadFix.cs:55-58): the pin reads `proxy` and so does the next statement; the LCS removes the second
            // `ldloc proxy`, and the slide moves the removal onto the pin's own load (the same local)
            const string Validate = "call PartWork::UseProxy|Void(System.Reflection.Assembly)";
            string[] head = { "ldtoken dc.Options", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "stloc.0" };
            var p7 = head.Concat(pin("ldloc.0", "callvirt System.Reflection.Assembly::get_Location|String()").Select(x => Regex.Replace(x, @"@(\d+)", mm => "@" + (int.Parse(mm.Groups[1].Value, CultureInfo.InvariantCulture) + head.Length))))
                         .Concat(new[] { "ldloc.0", Validate, "ret" }).ToArray();
            Explained("PIN", M(p7), M(head.Concat(new[] { "ldloc.0", Validate, "ret" }).ToArray()));
            // the same removal that also drops the next statement (kept code) is no pin removal (v3 shape)
            Unexplained(M(p7), M(head.Concat(new[] { "ret" }).ToArray()));
            // the coalesced directory also goes to a local that kept code reads: removing it changes that code
            string[] kept = { "ldtoken Hero", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "callvirt System.Reflection.Assembly::get_Location|String()", Dir, "dup", "brtrue.s @9", "pop", "ldstr \"\"",
                "stloc.1", "ldloc.1", "ldstr \"hlboot.dat\"", Comb, Sha, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @20", "ldstr \"GameProxy pin mismatch\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw",
                "ldloc.1", "call PartWork::Log|Void(String)", "ldarg.0", RunC, "ret" };
            Unexplained(M(kept), M("ldloc.1", "call PartWork::Log|Void(String)", "ldarg.0", RunC, "ret"));
            // the coalesced value is no pin material: `arg ?? ""` hashed by the pin is not removed with it (fail closed: the
            // dup's input must be owned)
            string[] arg = { "ldarg.1", "dup", "brtrue.s @5", "pop", "ldstr \"\"", Sha, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @12", "ldstr \"GameProxy pin mismatch\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw" };
            Unexplained(M(arg.Concat(new[] { "ldarg.0", RunC, "ret" }).ToArray()), M("ldarg.0", RunC, "ret"));
        }

        // StackFlow trusts the call-instance rows (finding p8c: NameplatePatch.Install was not followed because the static
        // CultureInfo.get_InvariantCulture was taken for an instance call on the `ldsflda` address below it)
        public static void TestRound7StackFlowTrustsTheRows(TestContext t)
        {
            var m = M("ldstr \"a\"", "ldloc.0", "dup", "brtrue.s @8", "pop", "ldsflda Part::_scale:System.Double",
                "call System.Globalization.CultureInfo::get_InvariantCulture|System.Globalization.CultureInfo()", "call System.Double::ToString|String(System.IFormatProvider)",
                "call System.String::Concat|String(String,String)", "pop", "ret");
            var f = StackFlow.Of(m, null, Ctx().InstanceCalls);
            TestContext.True(f.Ok, "the flow is followed");
            TestContext.Equal("7", string.Join(",", f.Consumers[5]), "the address is Double.ToString's receiver");
            TestContext.Equal("7", string.Join(",", f.Consumers[6]), "get_InvariantCulture is static: its value is ToString's argument");
            TestContext.True(f.Consumers[7].Contains(8) && f.Consumers[2].Contains(8), "the two `??` paths join at Concat");
        }

        // ================================================================ M1 B5a (the first ported parts 01, 02, 14)
        // Each engine fix of B5a with its negative; the false rejects were found on the real parts (engineering review B5a).

        // SplitEntryCounter: the build's counter and the part's first breadcrumb mark, both new at the entry of a counted
        // method (CorpseRotationPatch.AfterPin), are one LCS hunk; it is split after the exact counter statement
        public static void TestB5aEntryCounterThenBreadcrumb(TestContext t)
        {
            string[] crumb = { "ldstr \"p1.after.enter\"", Enter };
            string[] hit = { "ldc.i4.s 12", Hit1 };
            Explained("COUNTER,BREADCRUMB", M(Tail), M(With(hit.Concat(crumb).ToArray())), Counted("Part::Do"));
            const string Prefix = "Part::Pre|Void(Part,Int32)";
            Explained("COUNTER,BREADCRUMB", MK(Prefix, "", Tail),
                      MK(Prefix, "", With(new[] { "ldc.i4.3", "ldarg.1", Hit2 }.Concat(crumb).ToArray())), MultiCounted(Prefix));
            // the split never relaxes a rule: what follows the counter is classified alone (a log call is no breadcrumb)
            Unexplained(M(Tail), M(With("ldc.i4.s 12", Hit1, "ldstr \"p1.after.enter\"", Log)), Counted("Part::Do"));
            // a breadcrumb before the counter: no split (the counter is not at the entry)
            Unexplained(M(Tail), M(With(crumb.Concat(hit).ToArray())), Counted("Part::Do"));
            // a method patch-methods.tsv does not count: the counter piece stays unexplained
            Unexplained(M(Tail), M(With(hit.Concat(crumb).ToArray())));
        }

        // HookHub.AddEvent's probe (CoopReviveFix's ReviveDamageBoundary::Invoke): null, or HookHub.Method(typeof(T), name)
        // with no argument types where T::name is a probe row of this part; its name string is no string HOOK must remove
        // and its designator converts no lookup (ProbeForm, ProbeNames, ProbeDesignators)
        public static void TestB5aAddEventProbe(TestContext t)
        {
            string[] handler = { "ldnull", "ldftn Part::OnHit|Void(Int32)", "newobj System.Action`1<System.Int32>::.ctor|Void(Object,IntPtr)" };
            var r = M(With(new[] { "ldtoken dc.Hook_Entity", TypeOf, "ldstr \"applyAttackResult\"", GetEvent, "ldnull" }.Concat(handler).Concat(new[] { AddHandler }).ToArray()));
            IlMethod C(params string[] probe) => M(With(new[] { "ldc.i4.s 14", "ldtoken dc.Hook_Entity", TypeOf, "ldstr \"applyAttackResult\"", HubEvent }.Concat(handler).Concat(probe).Concat(new[] { HubAddEvent }).ToArray()));
            ClassContext Part14(int rowPart = 14, string row = "Part::Invoke") { var c = new ClassContext { ModuleIdValue = 14 }; if (row != null) c.ProbeParts[row] = rowPart; return c; }
            string[] probe = { "ldtoken Part", TypeOf, "ldstr \"Invoke\"", Empty, HubMethod };
            AllExplained(r, C("ldnull"), Part14());
            AllExplained(r, C(probe), Part14());
            Unexplained(r, C(probe), Part14(rowPart: 2));                                       // the probe row is another part's
            Unexplained(r, C(probe), Part14(row: null));                                         // no probe row
            Unexplained(r, C("ldtoken Part", TypeOf, "ldstr \"Other\"", Empty, HubMethod), Part14());   // another method
            Unexplained(r, C("ldtoken Part", TypeOf, "ldstr \"Invoke\"", "ldc.i4.1", "newarr System.Type", "dup", "ldc.i4.0", "ldtoken System.Int32", TypeOf, "stelem.ref", HubMethod), Part14());  // argument types
            Unexplained(r, C("ldsfld Part::Probe:System.Reflection.MethodBase"), Part14());          // not the designator
            // the probe adds no lookup to pair: a second, real designator without its lookup is still unexplained
            Unexplained(r, M(With(new[] { "ldtoken Legacy", TypeOf, "ldstr \"Bar\"", Empty, HubMethod, "pop", "ldc.i4.s 14", "ldtoken dc.Hook_Entity", TypeOf, "ldstr \"applyAttackResult\"", HubEvent }
                .Concat(handler).Concat(probe).Concat(new[] { HubAddEvent }).ToArray())), Part14());
        }

        // CarrierOfR (DeadCameraPatch.SelectTarget): R already returns from inside a try through one return-value local; the
        // breadcrumb try/finally turns R's early `ret` into `stloc <that local>; leave` to the exit. Accepted only when the C
        // carrier is the image of an R local that is itself only a return-value carrier
        public static void TestB5aBreadcrumbReusesTheReturnCarrier(TestContext t)
        {
            const string Get = "call PartWork::Get|Int32(Int32)", Use = "call PartWork::Use|Void(Int32)";
            const string Key = "Part::Sel|Int32(Int32,Boolean)";
            // R: if (b) return x; try { return Get(x); } catch { return x; }
            var r = MK(Key, "", "ldarg.1", "brtrue.s @4", "ldarg.0", "ret", "ldarg.0", Get, "stloc.0", "leave.s @12", "pop", "ldarg.0", "stloc.0", "leave.s @12", "ldloc.0", "ret",
                       "eh Catch try=4+4 h=8+4 System.Exception");
            var c = MK(Key, "", "ldstr \"p2.s.enter\"", Enter, "ldarg.1", "brtrue.s @7", "ldarg.0", "stloc.0", "leave.s @18", "ldarg.0", Get, "stloc.0", "leave.s @18", "pop", "ldarg.0", "stloc.0", "leave.s @18",
                       "ldstr \"p2.s.exit\"", Exit, "endfinally", "ldloc.0", "ret", "eh Catch try=7+4 h=11+4 System.Exception", "eh Finally try=2+13 h=15+3");
            AllExplained(r, c, P(2));
            // negative: R's local is also read by other code (it is no return-value carrier), so the reuse is unexplained
            var rn = MK(Key, "", "ldarg.1", "brtrue.s @4", "ldarg.0", "ret", "ldarg.0", Get, "stloc.0", "leave.s @14", "pop", "ldarg.0", "stloc.0", "ldloc.0", Use, "leave.s @14", "ldloc.0", "ret",
                        "eh Catch try=4+4 h=8+6 System.Exception");
            var cn = MK(Key, "", "ldstr \"p2.s.enter\"", Enter, "ldarg.1", "brtrue.s @7", "ldarg.0", "stloc.0", "leave.s @20", "ldarg.0", Get, "stloc.0", "leave.s @20", "pop", "ldarg.0", "stloc.0", "ldloc.0", Use, "leave.s @20",
                        "ldstr \"p2.s.exit\"", Exit, "endfinally", "ldloc.0", "ret", "eh Catch try=7+4 h=11+6 System.Exception", "eh Finally try=2+15 h=17+3");
            Unexplained(rn, cn, P(2));
        }

        // Remap copies the local index: with an ENTRY constructor in the part the gate remaps every R method (operandMap is
        // not empty), and a local Harmony instance or target must still be the same expression
        public static void TestB5aRemapKeepsLocals(TestContext t)
        {
            const string RT = "flags=Public, BeforeFieldInit;base=ModCore.Mods.ModBase;ifaces=[];attrs=[]";
            string[] locals = { "ldnull", "stloc.0", "ldnull", "stloc.1", "ldnull", "stloc.2" };
            Dump Side(bool c, params string[] install) => new Dump().T("CoopDeadCameraFix", c ? TMeta : RT)
                .Mt(c ? "CoopDeadCameraFix::.ctor|Void()" : "CoopDeadCameraFix::.ctor|Void(ModCore.Mods.ModInfo)", c ? CCtorMeta : RCtorMeta,
                    c ? new[] { "ldarg.0", "call System.Object::.ctor|Void()", "ret" } : new[] { "ldarg.0", "ldarg.1", "call ModCore.Mods.ModBase::.ctor|Void(ModCore.Mods.ModInfo)", "ret" })
                .T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Install|Void()", MMeta, locals.Concat(install).Concat(new[] { "ret" }).ToArray());
            var r = Side(false, "ldloc.2", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HarmonyPatch, "pop");
            var ok = ParityGate.Run(Input(r, Side(true, "ldc.i4.2", "ldloc.2", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch), "CoopDeadCameraFix", "DeadCameraPatch"));
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0", ok.Verdict, "local Harmony instance and target (" + string.Join(" / ", ok.Report) + ")");
            TestContext.True(ok.Summary.Single().Contains("ENTRY="), "the ENTRY mapping is in play: " + ok.Summary.Single());
            // negative: another local as the Harmony instance
            var bad = ParityGate.Run(Input(r, Side(true, "ldc.i4.2", "ldloc.1", "ldloc.0", "ldnull", "ldloc.1", "ldnull", "ldnull", HubPatch), "CoopDeadCameraFix", "DeadCameraPatch"));
            TestContext.True(!bad.Pass && bad.Unexplained >= 1, "another local: " + bad.Verdict);
        }

        // a removed pin field under PIN: ILTool's meta prints a string constant as const=String:"<value>"; the value must be
        // exactly 64 hex digits
        public static void TestB5aPinFieldConstantForm(TestContext t)
        {
            ParityInput Make(string value)
            {
                var r = new Dump().T("PartX", TMeta).F("PartX::BasePin:String", "flags=Public, Static, Literal, HasDefault;sig=String;const=String:\"" + value + "\";attrs=[]").Mt("PartX::Do|Void()", MMeta, "ret");
                var input = Input(r, new Dump().T("PartX", TMeta).Mt("PartX::Do|Void()", MMeta, "ret"), "PartX");
                var h = Regex.Match(string.Join("\n", ParityGate.Run(input).Report), @"UNEXPLAINED field-removed\tPartX::BasePin:String\t-\t([0-9A-F]{16})").Groups[1].Value;
                TestContext.True(h.Length == 16, "report names the R hash");
                input.AllowlistLines = new[] { "field-removed\tPartX::BasePin:String\t-\t" + h + "\tPIN\t02" };
                return input;
            }
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=1 unused=0", ParityGate.Run(Make(Hex64)).Verdict, "the real meta form");
            TestContext.True(!ParityGate.Run(Make(Hex64.Substring(1))).Pass, "63 hex digits are no pin");
            TestContext.True(!ParityGate.Run(Make(Hex64 + "0")).Pass, "65 hex digits are no pin");
            TestContext.True(!ParityGate.Run(Make("not a pin")).Pass, "a message is no pin");
        }

        // gap G4-B5-3 (B4 review R1-F10, mutant m21): parts/order.tsv's SRC column of an edited or deleted row is the hash of
        // that SRC file (R-opt's key.txt lines); a new file has no SRC file of its name
        public static void TestB5aOrderSrcColumn(TestContext t)
        {
            var input = Input(new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Run|Void()", MMeta, "ret"),
                              new Dump().T("DeadCameraPatch", TMeta).Mt("DeadCameraPatch::Run|Void()", MMeta, "ret"), "DeadCameraPatch");
            string other = Hex64.Substring(0, 63) + "8";
            input.SrcLines = new[] { "src parts/02-DeadCamera/DeadCameraPatch.cs " + Hex64, "src parts/02-DeadCamera/Old.cs " + other, "src pack/PackRuntime.cs " + Hex64 };
            string[] Rows(string editedHash, string deletedHash) => new[] { "1\t02-DeadCamera\tDeadCameraPatch.cs\t" + editedHash + "\tedited\tnote", "2\t02-DeadCamera\tOld.cs\t" + deletedHash + "\tdeleted" };
            input.OrderLines = Rows(Hex64, other);
            TestContext.Equal("G-PARITY: PASS parts=1 unexplained=0 allowlist=0 unused=0", ParityGate.Run(input).Verdict, "the SRC hashes");
            input.OrderLines = Rows(other, other);                                                        // m21: an edited row one digit off
            var res = ParityGate.Run(input);
            TestContext.True(!res.Pass && res.Errors.Any(e => e.Contains("DeadCameraPatch.cs (edited) has SRC SHA-256 " + other)), "edited row with another hash: " + string.Join(" | ", res.Errors));
            input.OrderLines = Rows(Hex64, Hex64);                                                        // a deleted row with another file's hash
            TestContext.True(ParityGate.Run(input).Errors.Any(e => e.Contains("Old.cs (deleted) has SRC SHA-256")), "deleted row with another hash");
            input.OrderLines = new[] { "1\t02-DeadCamera\tNope.cs\t" + Hex64 + "\tedited" };
            TestContext.True(ParityGate.Run(input).Errors.Any(e => e.Contains("parts/02-DeadCamera/Nope.cs is edited but is no SRC file")), "no SRC file");
            input.OrderLines = new[] { "1\t02-DeadCamera\tOld.cs\t-\tnew" };
            TestContext.True(ParityGate.Run(input).Errors.Any(e => e.Contains("parts/02-DeadCamera/Old.cs is new but SRC has that file")), "a new file SRC has");
            input.OrderLines = new[] { "1\t02-DeadCamera\tFresh.cs\t-\tnew" };
            TestContext.True(ParityGate.Run(input).Pass, "a new file SRC does not have");
            // the unit-test form (no key.txt lines) checks nothing; an empty key list is an error
            input.OrderLines = Rows(other, other); input.SrcLines = null;
            TestContext.True(ParityGate.Run(input).Pass, "SrcLines null: not checked");
            input.SrcLines = new string[0];
            TestContext.True(ParityGate.Run(input).Errors.Any(e => e.Contains("R-opt key.txt lists no SRC part file")), "an empty key list");
        }

        // ================================================================ M1 B5b (parts 03 CoopDiag and 05 DownedAnchor)
        // Each engine change of B5b with its negatives; the false rejects were found on the real parts (engineering review B5b).
        const string GetMethod5B = "callvirt System.Type::GetMethod|System.Reflection.MethodInfo(String,System.Reflection.BindingFlags,System.Reflection.Binder,System.Type[],System.Reflection.ParameterModifier[])";
        const string MakeByRef = "callvirt System.Type::MakeByRefType|System.Type()";
        static string[] TypeArr(params string[][] elems)
        {
            var l = new List<string> { "ldc.i4." + elems.Length, "newarr System.Type" };
            for (int i = 0; i < elems.Length; i++) { l.Add("dup"); l.Add("ldc.i4." + i); l.AddRange(elems[i]); l.Add("stelem.ref"); }
            return l.ToArray();
        }
        static string[] Tok(string x) => new[] { "ldtoken " + x, TypeOf };
        static string[] BrTok(string x) => new[] { "ldtoken " + x, TypeOf, MakeByRef };

        // gap G-B5-1 (round-8 finding R8-2): TARGET's parameter types read `typeof(T).MakeByRefType()` (inline: v8-t6x,
        // InventorySlotPatch.cs:73-74) and a local stored once with it (DownedAnchorPatch.cs:83-86: v8-t2c) as T&, on both
        // sides; a moved by-reference position, a by-value type in its place and a local stored twice stay unexplained
        public static void TestB5bByRefTargetTypes(TestContext t)
        {
            string[] loc = { "ldloc.0" };
            string[] head = { "ldtoken System.Double", TypeOf, MakeByRef, "stloc.0" };
            IlMethod R(string[] h, string[] types) => M(With(h.Concat(new[] { "ldtoken Legacy", TypeOf, "ldstr \"Resolve\"", "ldc.i4.s 52", "ldnull" }).Concat(types).Concat(new[] { "ldnull", GetMethod5B, "stloc.1" }).ToArray()));
            IlMethod C(string[] h, string[] types) => M(With(h.Concat(new[] { "ldtoken Legacy", TypeOf, "ldstr \"Resolve\"" }).Concat(types).Concat(new[] { HubMethod, "castclass System.Reflection.MethodInfo", "stloc.1" }).ToArray()));
            var rl = R(head, TypeArr(Tok("Hero"), Tok("System.Double"), loc, loc));
            AllExplained(rl, C(head, TypeArr(Tok("Hero"), Tok("System.Double"), loc, loc)));                    // v8-t2c: the local on both sides
            Unexplained(rl, C(head, TypeArr(Tok("Hero"), loc, Tok("System.Double"), loc)));                     // the by-reference position moved
            Unexplained(rl, C(head, TypeArr(Tok("Hero"), Tok("System.Double"), Tok("System.Double"), loc)));    // a by-value type in a by-reference place
            var ri = R(new string[0], TypeArr(Tok("System.String"), BrTok("System.String")));
            AllExplained(ri, C(new string[0], TypeArr(Tok("System.String"), BrTok("System.String"))));          // v8-t6x: inline on both sides
            Unexplained(ri, C(new string[0], TypeArr(Tok("System.String"), Tok("System.String"))));             // the by-reference type dropped
            Unexplained(ri, C(new string[0], TypeArr(Tok("System.String"), BrTok("System.Int32"))));            // another element type
            // a local stored twice is not followed (no single value)
            string[] twice = head.Concat(new[] { "ldtoken System.Int32", TypeOf, MakeByRef, "stloc.0" }).ToArray();
            Unexplained(R(twice, TypeArr(Tok("Hero"), Tok("System.Double"), loc, loc)), C(twice, TypeArr(Tok("Hero"), Tok("System.Double"), loc, loc)));
            // MakeByRefType of a by-reference type (T&&) is no parameter type
            Unexplained(R(new string[0], TypeArr(new[] { "ldtoken System.String", TypeOf, MakeByRef, MakeByRef })), C(new string[0], TypeArr(new[] { "ldtoken System.String", TypeOf, MakeByRef, MakeByRef })));
        }

        // the latest-match alignment (part 05 DownedAnchorPatch.Install: the deleted pin check `var original=typeof(ModEntry)
        // .Assembly; ...` before the kept `var mod=typeof(ModEntry);`): taken only when the earliest one uses the locals
        // inconsistently; its hunks are classified by the same rules
        public static void TestB5bLateAlignment(TestContext t)
        {
            const string Sha = "call CoopPackRuntime.PackPins::Sha256|String(String)", StrNe = "call System.String::op_Inequality|Boolean(String,String)";
            const string Use = "call PartWork::UseT|Void(System.Type,String)";
            string[] pin = { "ldtoken ModEntry", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "stloc.0", "ldloc.0", "callvirt System.Reflection.Assembly::get_Location|String()",
                Sha, "ldstr \"" + Hex64 + "\"", StrNe, "brfalse.s @15", "ldstr \"GameProxy pin mismatch\"", "newobj System.InvalidOperationException::.ctor|Void(String)", "throw" };   // @15: after `ldarg.0; pop` and the 13 pin instructions
            string[] kept(int l) => new[] { "ldtoken ModEntry", TypeOf, "stloc." + l, "ldloc." + l, "ldstr \"a\"", Use, "ldloc." + l, "ldstr \"b\"", Use };
            // the tail differs (another call), so no common suffix reaches the kept statement, as in DownedAnchorPatch.Install
            string[] end(int l, string call) => new[] { "ldloc." + l, "ldstr \"c\"", call };
            const string Old = "call PartWork::Old|Void(System.Type,String)", New = "call PartWork::New|Void(System.Type,String)";
            var r = M(With(new[] { "ldarg.0", "pop" }.Concat(pin).Concat(kept(1)).Concat(end(1, Old)).ToArray()));
            var c = M(With(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(end(0, New)).ToArray()));
            TestContext.True(IlDiff.Diff(r, c).LateAlignment, "the earliest alignment pairs the kept store with the pin's; the late one is taken");
            var h = Diff(r, c);
            TestContext.Equal("PIN,null", Classes(h), "the pin removal is PIN, the changed call stays unexplained (" + string.Join(" | ", h.Select(x => x.Why)) + ")");
            // a method whose earliest alignment is consistent keeps it
            var c2 = M(With(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(end(0, Old)).ToArray()));
            TestContext.True(!IlDiff.Diff(c2, c2).LateAlignment && !IlDiff.Diff(M(With("ldarg.0", "pop")), M(With("ldarg.0"))).LateAlignment, "consistent alignments stay early");
            // the late alignment relaxes nothing: a kept load of another local stays a "locals" hunk
            var c3 = M(With(new[] { "ldarg.0", "pop" }.Concat(kept(0)).Concat(end(2, New)).ToArray()));
            TestContext.True(Diff(r, c3).Any(x => x.Kind == "locals" || x.Class == null), "another local is still a difference");
            // the late alignment starts at the matched prefix's last statement boundary and keeps the prefix before it (part 05:
            // the prefix runs into the pin's `ldtoken ModEntry; GetTypeFromHandle`; a late alignment of the whole method
            // re-pairs the earlier statements, `ldnull; stloc.2; ...`, and fails there)
            var sm = M("ldarg.0", "pop", "ldtoken ModEntry", TypeOf, "stloc.0", "ret");
            TestContext.Equal(2, IlDiff.StatementStart(sm, 4), "before the open typeof");
            TestContext.Equal(2, IlDiff.StatementStart(sm, 3), "inside the statement");
            TestContext.Equal(5, IlDiff.StatementStart(sm, 5), "after the store");
            TestContext.Equal(0, IlDiff.StatementStart(sm, 0), "no prefix");
            var dl = IlDiff.Diff(r, c);
            TestContext.True(dl.MapR[0] == 0 && dl.MapR[1] == 1 && dl.MapR[2] < 0, "the prefix statement `ldarg.0; pop` stays matched, the pin's typeof is removed");
        }

        // a branch's short and long encodings align (part 03 CoopDiagHooks.AfterFrame: the STALL-ended tail lengthened a jump);
        // the target must still be the matching place
        public static void TestB5bShortAndLongBranch(TestContext t)
        {
            var r = M("ldarg.1", "brfalse.s @4", "ldstr \"a\"", Log, "ret");
            TestContext.Equal(0, Diff(r, M("ldarg.1", "brfalse @4", "ldstr \"a\"", Log, "ret")).Count, "brfalse.s and brfalse are one instruction");
            Unexplained(r, M("ldarg.1", "brtrue @4", "ldstr \"a\"", Log, "ret"));                                // another condition
            Unexplained(r, M("ldarg.1", "brfalse @2", "ldstr \"a\"", Log, "ret"));                               // another target
            TestContext.Equal("brfalse", IlParse.LongBranch("brfalse.s"), "long form"); TestContext.Equal("leave", IlParse.LongBranch("leave.s"), "leave");
            TestContext.Equal("ldloc.s", IlParse.LongBranch("ldloc.s"), "no branch: unchanged");
        }

        // BREADCRUMB's tail form (migration design 2.2 row 3: CoopDiag's STALL lines append LastStep.Tail()):
        // Log(line) -> Log(string.Concat(line, " ", LastStep.Tail())) in the part a breadcrumb-tail row names
        public static void TestB5bCrumbTail(TestContext t)
        {
            const string Warn = "call CoopDiagLog::Warn|Void(String)", Tail3 = "call TwinCells.Diagnostics.LastStep::Tail|String()", Concat2 = "call System.String::Concat|String(String,String)", Concat3 = "call System.String::Concat|String(String,String,String)";
            string[] line = { "ldstr \"[CoopDiag] STALL frame loop silent for \"", "ldarg.1", Concat2 };
            var r = M(With(line.Concat(new[] { Warn }).ToArray()));
            IlMethod C(params string[] tail) => M(With(line.Concat(tail).Concat(new[] { Warn }).ToArray()));
            Explained("BREADCRUMB", r, C("ldstr \" \"", Tail3, Concat3), P(3));
            Unexplained(r, C("ldstr \" \"", Tail3, Concat3), P(2));                                               // the row is part 03's
            Unexplained(r, C("ldstr \"; \"", Tail3, Concat3), P(3));                                              // another separator
            Unexplained(r, C("ldstr \" \"", "call TwinCells.Diagnostics.LastStep::Other|String()", Concat3), P(3));  // not the row's member
            Unexplained(r, C("ldstr \" \"", Tail3, Concat3, "pop", "ldstr \"x\""), P(3));                         // the line goes elsewhere
            Unexplained(r, C("ldstr \" \"", Tail3, Concat3, "ldstr \"x\"", Concat2), P(3));                       // more text rides along
            Unexplained(M(With("ldarg.1", Warn)), M(With("ldarg.2", "ldstr \" \"", Tail3, Concat3, Warn)), P(3)); // another line value
            TestContext.True(RealRules().Extra("breadcrumb-tail", "TwinCells.Diagnostics.LastStep::Tail") == "03", "the reviewed row (part 03)");
        }

        // PROXYV's D-M1-12 form: a verifier's verdict (its result, or its out local) becomes the proxyv-core constant at the
        // same consumer (CoopDiagHooks.Install: ProxySymbolic=Validate(.., out raw); ProxyRaw=raw; -> = "core"; = "core";)
        public static void TestB5bProxyCore(TestContext t)
        {
            const string Validate = "call CoopDiagProxyCheck::Validate|String(System.Reflection.Assembly,String&)";
            const string SetSym = "call Part::set_ProxySymbolic|Void(String)", SetRaw = "call Part::set_ProxyRaw|Void(String)";
            var r = M(With("ldtoken dc.pr.Game", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "ldloca.s 0", Validate, SetSym, "ldloc.0", SetRaw));
            Explained("PROXYV,PROXYV", r, M(With("ldstr \"core\"", SetSym, "ldstr \"core\"", SetRaw)));
            Unexplained(r, M(With("ldstr \"kore\"", SetSym, "ldstr \"core\"", SetRaw)));                          // not the proxyv-core constant
            Unexplained(r, M(With("ldstr \"core\"", SetSym, "ldloc.0", SetRaw)));                                 // the out local kept, never written
            Unexplained(r, M(With("ldstr \"core\"", SetSym, "ldstr \"core\"", "call Part::set_Other|Void(String)")));   // another sink
            // a value that is no verifier result does not become core
            Unexplained(M(With("call PartWork::Name|String()", SetSym)), M(With("ldstr \"core\"", SetSym)));
            // one sink of two values in one hunk: both verdicts become core; a removed value that is no verdict (a constant the
            // hunk also removes) does not (B5b unit mutant v7)
            const string Log2 = "call Part::Log2|Void(String,String)";
            string[] verify = { "ldtoken dc.pr.Game", TypeOf, "callvirt System.Type::get_Assembly|System.Reflection.Assembly()", "ldloca.s 0", Validate };
            Explained("PROXYV", M(With(verify.Concat(new[] { "ldloc.0", Log2 }).ToArray())), M(With("ldstr \"core\"", "ldstr \"core\"", Log2)));
            Unexplained(M(With(new[] { "ldstr \"raw\"" }.Concat(verify).Concat(new[] { Log2 }).ToArray())), M(With("ldstr \"core\"", "ldstr \"core\"", Log2)));
            // a field of a verifier type is no verdict (only a verifier call's result or its out local is)
            Unexplained(M(With("ldsfld CoopDiagProxyCheck::Expected:String", SetSym)), M(With("ldstr \"core\"", SetSym)));
            TestContext.True(RealRules().Has("proxyv-core", "core"), "the reviewed row");
        }

        // GATE retypes an old gate type inside generic arguments, arrays and signatures (CoopDiagHooks.Counters' lambdas)
        public static void TestB5bGateRetype(TestContext t)
        {
            var rules = RealRules();
            TestContext.Equal("System.Func`2<TwinCells.Platform.FaultGate,Boolean>", IlClassify.Retype("System.Func`2<CoopDiagFaultGate,Boolean>", rules), "a generic argument");
            TestContext.Equal("CoopDiagHooks/<>c::<Counters>b__#_0|Boolean(TwinCells.Platform.FaultGate)", IlClassify.Retype("CoopDiagHooks/<>c::<Counters>b__#_0|Boolean(CoopDiagFaultGate)", rules), "a lambda parameter");
            TestContext.Equal("CoopDiagFaultGate::Fault|Boolean()", IlClassify.Retype("CoopDiagFaultGate::Fault|Boolean()", rules), "a member's owner is the member map's, not retyped");
            TestContext.Equal("Part::X:CoopDiagFaultGateX", IlClassify.Retype("Part::X:CoopDiagFaultGateX", rules), "a longer name is no gate type");
            Explained("GATE", M(With("ldc.i4.1", "newarr CoopDiagFaultGate", "pop")), M(With("ldc.i4.1", "newarr TwinCells.Platform.FaultGate", "pop")));
            Explained("GATE", M(With("call System.Linq.Enumerable::Where|System.Collections.Generic.IEnumerable`1<!!0>(System.Collections.Generic.IEnumerable`1<!!0>,System.Func`2<!!0,Boolean>)`1<CoopDiagFaultGate>", "pop")),
                      M(With("call System.Linq.Enumerable::Where|System.Collections.Generic.IEnumerable`1<!!0>(System.Collections.Generic.IEnumerable`1<!!0>,System.Func`2<!!0,Boolean>)`1<TwinCells.Platform.FaultGate>", "pop")));
            Unexplained(M(With("ldc.i4.1", "newarr CoopDiagFaultGate", "pop")), M(With("ldc.i4.1", "newarr System.Object", "pop")));              // another type
            Unexplained(M(With("ldc.i4.1", "newarr CoopDiagStat", "pop")), M(With("ldc.i4.1", "newarr TwinCells.Platform.FaultGate", "pop")));        // not a gate type
            Unexplained(M(With("ldc.i4.1", "newarr CoopDiagFaultGate", "pop")), M(With("ldc.i4.2", "newarr TwinCells.Platform.FaultGate", "pop")));  // a changed count rides along
        }

        // gap G-B5-2 (B1 R2-F8, R4-F14: "HELPER has no positional form for a pin-table dictionary lookup"): the pin-table form
        // of CoopDiag's helper. The C helper inserts a MethodBase after the String key; the inserted argument is a target
        // designator naming the helper-pinkey row's target, which agrees with R's own pin-table row (type, member, parameter
        // count, read from R's newobj of the helper-pintable constructor)
        public static void TestB5bHelperPinTable(TestContext t)
        {
            const string RowCtor = "newobj CoopDiagPinTable/Row::.ctor|Void(String,String,String,String,Int32)";
            const string RHelper = "call Hooks::Patch|Void(HarmonyLib.Harmony,String,System.Type)", CHelper = "call Hooks::Patch|Void(HarmonyLib.Harmony,String,System.Reflection.MethodBase,System.Type)";
            const string RowMeta = "flags=Public, HideBySig, SpecialName, RTSpecialName;impl=IL;sig=20:Void(String,String,String,String,Int32);params=[];attrs=[];maxstack=8;initlocals=False";
            const string HMetaR = "flags=Private, Static, HideBySig;impl=IL;sig=00:Void(HarmonyLib.Harmony,String,System.Type);params=[];attrs=[];maxstack=8;initlocals=False";
            const string HMetaC = "flags=Private, Static, HideBySig;impl=IL;sig=00:Void(HarmonyLib.Harmony,String,System.Reflection.MethodBase,System.Type);params=[];attrs=[];maxstack=8;initlocals=False";
            Dump Table(Dump d, string member, int n) => d.T("CoopDiagPinTable", TMeta).T("CoopDiagPinTable/Row", TMeta)
                .Mt("CoopDiagPinTable/Row::.ctor|Void(String,String,String,String,Int32)", RowMeta, "ret")
                .Mt("CoopDiagPinTable::.cctor|Void()", MMeta, "ldstr \"frame\"", "ldstr \"base\"", "ldstr \"Legacy\"", "ldstr \"" + member + "\"", "ldc.i4." + n, RowCtor, "pop", "ret");
            Dump RS(int n) => Table(new Dump(), "OnFrameUpdate", n).T("Hooks", TMeta).Mt("Hooks::Patch|Void(HarmonyLib.Harmony,String,System.Type)", HMetaR, "ret")
                .Mt("Hooks::Install|Void()", MMeta, "ldnull", "ldstr \"frame\"", "ldnull", RHelper, "ret");
            var r = RS(1);
            Dump CN(int n, string key, string name, params string[][] types) => Table(new Dump(), "OnFrameUpdate", n).T("Hooks", TMeta).Mt("Hooks::Patch|Void(HarmonyLib.Harmony,String,System.Reflection.MethodBase,System.Type)", HMetaC, "ret")
                .Mt("Hooks::Install|Void()", MMeta, new[] { "ldnull", "ldstr \"" + key + "\"", "ldtoken Legacy", TypeOf, "ldstr \"" + name + "\"" }.Concat(TypeArr(types)).Concat(new[] { HubMethod, "ldnull", CHelper, "ret" }).ToArray());
            Dump C(string key, string name, params string[][] types) => CN(1, key, name, types);
            ParityResult Run(Dump rr, Dump cc, params string[] pinkeys)
            {
                var input = Input(rr, cc, "Hooks", "CoopDiagPinTable", "CoopDiagPinTable/Row");
                input.SigmapLines = new[] { "02\tHELPER\tHooks::Patch|Void(HarmonyLib.Harmony,String,System.Type)\tHooks::Patch|Void(HarmonyLib.Harmony,String,System.Reflection.MethodBase,System.Type)\ttest" };
                // the repository's helper-pintable row (CoopDiagPinTable/Row::.ctor, positions 0,2,3,4) reads the sample's table
                input.RulesLines = ruleLines.Concat(pinkeys.Select(p => "helper-pinkey\t" + p + "\ttest")).ToArray();
                return ParityGate.Run(input);
            }
            const string Row = "02:frame\tLegacy::OnFrameUpdate(System.Double)";
            var ok = Run(r, C("frame", "OnFrameUpdate", Tok("System.Double")), Row);
            TestContext.True(ok.Pass && ok.Summary.Single().Contains("HELPER="), "the pin-table form: " + ok.Verdict + " / " + string.Join(" | ", ok.Summary) + " / " + string.Join(" | ", ok.Errors) + " / " + string.Join(" | ", ok.Report.Where(l => l.Contains("why"))));
            TestContext.True(!Run(r, C("frame", "OnFrameUpdate", Tok("System.Double")), "02:frame\tLegacy::OnFrameUpdate(System.Int32)").Pass, "the row names other parameter types");
            TestContext.True(!Run(r, C("frame", "OnFrameUpdate", Tok("System.Int32")), Row).Pass, "the site names other parameter types than the row");
            TestContext.True(!Run(r, C("frame", "OnFrameUpdate", Tok("System.Double"))).Pass, "no helper-pinkey row");
            TestContext.True(!Run(r, C("frame2", "OnFrameUpdate", Tok("System.Double")), Row, "02:frame2\tLegacy::OnFrameUpdate(System.Double)").Pass, "the key changed at the site");
            // the row and the site agree but R's pin table names another member or another parameter count
            TestContext.True(!Run(r, C("frame", "OnFrameUpdat2", Tok("System.Double")), "02:frame\tLegacy::OnFrameUpdat2(System.Double)").Pass, "R's row names another member");
            TestContext.True(!Run(r, C("frame", "OnFrameUpdate", Tok("System.Double"), Tok("System.Double")), "02:frame\tLegacy::OnFrameUpdate(System.Double,System.Double)").Pass, "R's row has another parameter count");
            // a by-reference parameter type is T& in the site's key (gap G-B5-1 in the pin-table form; B5b unit mutant v1)
            string[][] byRef = { Tok("Hero"), BrTok("System.Double") };
            const string RefRow = "02:frame\tLegacy::OnFrameUpdate(Hero,System.Double&)";
            var okRef = Run(RS(2), CN(2, "frame", "OnFrameUpdate", byRef), RefRow);
            TestContext.True(okRef.Pass, "a by-reference parameter: " + okRef.Verdict + " / " + string.Join(" | ", okRef.Report.Where(l => l.Contains("UNEXPLAINED") || l.Contains("why"))));
            TestContext.True(!Run(RS(2), CN(2, "frame", "OnFrameUpdate", byRef), "02:frame\tLegacy::OnFrameUpdate(Hero,System.Double)").Pass, "the row names the by-value type");
            TestContext.True(!Run(RS(2), CN(2, "frame", "OnFrameUpdate", Tok("Hero"), Tok("System.Double")), RefRow).Pass, "the site names the by-value type");
            // no R pin table (no helper-pintable constructor): fail closed
            var rNo = new Dump().T("CoopDiagPinTable", TMeta).T("CoopDiagPinTable/Row", TMeta).Mt("CoopDiagPinTable/Row::.ctor|Void(String,String,String,String,Int32)", RowMeta, "ret")
                .Mt("CoopDiagPinTable::.cctor|Void()", MMeta, "ret").T("Hooks", TMeta).Mt("Hooks::Patch|Void(HarmonyLib.Harmony,String,System.Type)", HMetaR, "ret").Mt("Hooks::Install|Void()", MMeta, "ldnull", "ldstr \"frame\"", "ldnull", RHelper, "ret");
            var cNo = new Dump().T("CoopDiagPinTable", TMeta).T("CoopDiagPinTable/Row", TMeta).Mt("CoopDiagPinTable/Row::.ctor|Void(String,String,String,String,Int32)", RowMeta, "ret")
                .Mt("CoopDiagPinTable::.cctor|Void()", MMeta, "ret").T("Hooks", TMeta).Mt("Hooks::Patch|Void(HarmonyLib.Harmony,String,System.Reflection.MethodBase,System.Type)", HMetaC, "ret")
                .Mt("Hooks::Install|Void()", MMeta, new[] { "ldnull", "ldstr \"frame\"", "ldtoken Legacy", TypeOf, "ldstr \"OnFrameUpdate\"" }.Concat(TypeArr(Tok("System.Double"))).Concat(new[] { HubMethod, "ldnull", CHelper, "ret" }).ToArray());
            TestContext.True(!Run(rNo, cNo, Row).Pass, "R's pin table has no row of the key");
        }
    }
}
