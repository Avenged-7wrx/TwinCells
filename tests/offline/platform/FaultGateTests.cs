// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of src/Platform/FaultGate.cs and FaultPolicies.cs (M1 B2a; migration design 1.5, infra.md 1.5 and 3.2): the
// five policies' values and edges, the consecutive/total rule, Ok() as the reset of the consecutive count only, the
// return shapes of the old gate copies (state, edge once, first + trip), the module-gate log lines, the trip decided
// exactly once under concurrency, and the QA gate fault (only with COOP_PROBE=1).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class FaultGateTests
    {
        private static SwitchSnapshot Env(params string[] pairs)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < pairs.Length; i += 2)
                env[pairs[i]] = pairs[i + 1];
            return SwitchTable.Read(n => env.TryGetValue(n, out var v) ? v : null);
        }

        // the 1-based index of the fault that trips a fresh gate when an Ok() follows every `run` faults
        private static int TripIndex(FaultPolicy p, int run, int limit)
        {
            var g = new FaultGate("t", p);
            for (int i = 1; i <= limit; i++)
            {
                if (g.FaultEdge())
                    return i;
                if (i % run == 0)
                    g.Ok();
            }

            return -1;
        }

        public static void TestPolicyValues(TestContext ctx)
        {
            TestContext.Equal("Standard 8/64|Diag 3/20|PartyHud 1/1|ReviveCost 3/16|Dialog 3/-", string.Join("|", FaultPolicies.All.Select(p => p.ToString())), "the five policies");
            TestContext.True(FaultPolicies.Dialog.Total == long.MaxValue, "Dialog has no total limit");
            foreach (var p in FaultPolicies.All)
                TestContext.True(p.IsValid, p.Name + " is valid");
            TestContext.True(!default(FaultPolicy).IsValid, "default(FaultPolicy) is not a policy");
            // the rule functions of ComboFix (8/64), ReviveCost (3/16), DialogPresence (3 consecutive, no total)
            TestContext.True(!FaultPolicies.Standard.ShouldTrip(7, 63) && FaultPolicies.Standard.ShouldTrip(8, 8) && FaultPolicies.Standard.ShouldTrip(1, 64), "Standard edges");
            TestContext.True(!FaultPolicies.ReviveCost.ShouldTrip(2, 15) && FaultPolicies.ReviveCost.ShouldTrip(3, 3) && FaultPolicies.ReviveCost.ShouldTrip(1, 16), "ReviveCost edges");
            TestContext.True(!FaultPolicies.Dialog.ShouldTrip(2, long.MaxValue - 1) && FaultPolicies.Dialog.ShouldTrip(3, 3), "Dialog edges");
            TestContext.True(FaultPolicies.PartyHud.ShouldTrip(1, 1), "PartyHud trips on the first fault");
            foreach (var bad in new Action[] { () => new FaultPolicy("x", 0, 5), () => new FaultPolicy("x", 1, 0), () => new FaultPolicy("", 1, 1) })
            {
                bool threw = false;
                try { bad(); } catch (ArgumentException) { threw = true; }
                TestContext.True(threw, "an invalid policy is refused");
            }
        }

        public static void TestPolicyEdgesByConsecutiveAndTotal(TestContext ctx)
        {
            // consecutive path: no Ok at all
            TestContext.Equal(8, TripIndex(FaultPolicies.Standard, int.MaxValue, 1000), "Standard trips on the 8th consecutive fault");
            TestContext.Equal(3, TripIndex(FaultPolicies.Diag, int.MaxValue, 1000), "Diag trips on the 3rd consecutive fault");
            TestContext.Equal(1, TripIndex(FaultPolicies.PartyHud, int.MaxValue, 1000), "PartyHud trips on the 1st fault");
            TestContext.Equal(3, TripIndex(FaultPolicies.ReviveCost, int.MaxValue, 1000), "ReviveCost trips on the 3rd consecutive fault");
            TestContext.Equal(3, TripIndex(FaultPolicies.Dialog, int.MaxValue, 1000), "Dialog trips on the 3rd consecutive fault");
            // total path: an Ok() after every (Consecutive - 1) faults keeps the consecutive count below its limit
            TestContext.Equal(64, TripIndex(FaultPolicies.Standard, 7, 1000), "Standard trips on the 64th fault in total");
            TestContext.Equal(20, TripIndex(FaultPolicies.Diag, 2, 1000), "Diag trips on the 20th fault in total");
            TestContext.Equal(16, TripIndex(FaultPolicies.ReviveCost, 2, 1000), "ReviveCost trips on the 16th fault in total");
            TestContext.Equal(-1, TripIndex(FaultPolicies.Dialog, 2, 100000), "Dialog never trips by total");
        }

        public static void TestOkResetsOnlyTheConsecutiveCount(TestContext ctx)
        {
            var g = new FaultGate("CoopX", FaultPolicies.Standard);
            for (int i = 0; i < 7; i++) g.Fail();
            TestContext.Equal(7, g.Consecutive, "consecutive after 7 faults");
            g.Ok();
            TestContext.True(g.Consecutive == 0 && g.Faults == 7 && !g.Tripped, "Ok resets consecutive, keeps the total");
            for (int i = 0; i < 7; i++) g.Fail();
            TestContext.True(!g.Tripped, "7 + Ok + 7 does not trip");
            g.Fail();
            TestContext.True(g.Tripped && g.Faults == 15, "the 8th consecutive fault trips");
            g.Ok();
            TestContext.True(g.Tripped && g.Consecutive == 0, "Ok never un-trips a gate");
            TestContext.True(g.Fail(), "Fail returns Tripped after the trip");
        }

        public static void TestReturnShapes(TestContext ctx)
        {
            // Fail(): the state after counting (PartyHud, TransitionGate, BranchVisibility, DeathSound copies)
            var s = new FaultGate("s", FaultPolicies.ReviveCost);
            TestContext.Equal("False,False,True,True", string.Join(",", Enumerable.Range(0, 4).Select(_ => s.Fail())), "Fail() returns Tripped");
            // FaultEdge(): true exactly once (CoopDiag, PadFix, BossTarget copies)
            var e = new FaultGate("e", FaultPolicies.Diag);
            TestContext.Equal("False,False,True,False,False", string.Join(",", Enumerable.Range(0, 5).Select(_ => e.FaultEdge())), "FaultEdge() is the trip edge");
            // FailReport(): (first, tripped now) (BossOutro copy)
            var r = new FaultGate("r", FaultPolicies.Diag);
            TestContext.Equal("True/False,False/False,False/True,False/False", string.Join(",", Enumerable.Range(0, 4).Select(_ => { var x = r.FailReport(); return x.First + "/" + x.TrippedNow; })), "FailReport()");
            // Fail(out first, out trip) (Nameplate copy)
            var o = new FaultGate("o", FaultPolicies.PartyHud);
            o.Fail(out bool f1, out bool t1);
            o.Fail(out bool f2, out bool t2);
            TestContext.True(f1 && t1 && !f2 && !t2, "Fail(out, out): first and trip on the first fault of PartyHud only");
        }

        public static void TestModuleGateLines(TestContext ctx)
        {
            var lines = new List<string>();
            var g = new FaultGate("CoopBossOutroFix", FaultPolicies.Standard) { Sink = lines.Add };
            var inner = new InvalidOperationException("boom");
            bool tripped = false;
            for (int i = 0; i < 10; i++)
                tripped = g.Fail("frame", new TargetInvocationException(inner));
            TestContext.True(tripped, "Fail(what, error) returns Tripped");
            TestContext.Equal("CoopBossOutroFix frame fault: boom|CoopBossOutroFix frame switched off for this session after 8 faults", string.Join("|", lines), "first fault and trip, innermost message");
            var hud = new List<string>();
            var h = new FaultGate("CoopPartyHud", FaultPolicies.PartyHud) { Sink = hud.Add };
            h.Fail("install", new TypeInitializationException("T", new Exception("first")));
            h.Fail("install", new Exception("second"));
            TestContext.Equal("CoopPartyHud install fault: first|CoopPartyHud install switched off for this session after 1 faults", string.Join("|", hud), "a 1/1 gate: first fault and trip together, then silence");
            // the LobbyCore / Opt form: the first fault, then every fault once tripped (their copies log n == 1 || Tripped)
            var opt = new List<string>();
            var o = new FaultGate("OptHost", new FaultPolicy("Two", 2, 64)) { Sink = opt.Add };
            var results = new List<bool>();
            foreach (var m in new[] { "a", "b", "c" })
                results.Add(o.Fail(new InvalidOperationException("outer", new Exception(m))));
            TestContext.Equal("False,True,True", string.Join(",", results), "Fail(error) returns Tripped");
            TestContext.Equal("OptHost fault: a|OptHost fault; part switched off for this session: b|OptHost fault; part switched off for this session: c",
                string.Join("|", opt), "LobbyCore/Opt text with the base exception's message");
            var o2 = new List<string>();
            var g2 = new FaultGate("CoopLobby", FaultPolicies.Standard) { Sink = o2.Add };
            for (int i = 0; i < 5; i++) g2.Fail(new Exception("e" + i));
            TestContext.Equal("CoopLobby fault: e0", string.Join("|", o2), "no line between the first fault and the trip");
            var quiet = new FaultGate("q", FaultPolicies.Standard) { Sink = _ => throw new Exception("sink") };
            quiet.Fail("frame", new Exception("x"));
            TestContext.Equal(1L, quiet.Faults, "a throwing sink is ignored and the fault is counted once");
            TestContext.Equal("", FaultGate.Innermost(null), "Innermost(null)");
        }

        // M1 B3a (gap G2-B3-4, mutant fault-trip-line-at-consecutive): the trip line is written at the trip, whichever limit
        // trips the gate, and only then (an Ok that resets the consecutive count makes no later fault a trip)
        public static void TestTripLineOnTheTotalPath(TestContext ctx)
        {
            var lines = new List<string>();
            var g = new FaultGate("CoopBossOutroFix", FaultPolicies.Standard) { Sink = lines.Add };
            int faults = 0;
            while (!g.Tripped && faults < 1000)
            {
                for (int i = 0; i < 7 && !g.Tripped; i++)
                {
                    g.Fail("frame", new Exception("e"));
                    faults++;
                }

                g.Ok();
            }

            TestContext.Equal(64, faults, "7 faults then Ok, repeated: the total limit (64) trips the Standard gate");
            TestContext.Equal("CoopBossOutroFix frame fault: e|CoopBossOutroFix frame switched off for this session after 64 faults", string.Join("|", lines),
                "the first fault, then the trip line at the 64th fault (none at an earlier 7th or 8th)");
            var c = new List<string>();
            var g2 = new FaultGate("CoopSteamInviteFix", FaultPolicies.Standard) { Sink = c.Add };
            for (int i = 0; i < 7; i++) g2.Fail("frame", new Exception("a"));
            g2.Ok();
            g2.Fail("frame", new Exception("b"));
            TestContext.True(!g2.Tripped && c.Count == 1, "an 8th fault after an Ok trips nothing and logs no trip line: " + string.Join("|", c));
        }

        // M1 B3a (gap G2-B3-4, mutants qa-ok-resets-before-throw and qa-owner-ignore-case; verifier test
        // verify-b2-platform-r2/adv/AdvR2Tests.cs TestQaGateFaultTripsAfterThePolicyCount): under TC_QA_FAULT a part's
        // try { Ok(); } catch { Fail(); } loop trips its gate after exactly the policy's consecutive count (Ok throws before it
        // would reset the count), and the gate owner matches ordinally
        public static void TestQaGateFaultTripsAfterThePolicyCount(TestContext ctx)
        {
            try
            {
                foreach (var (p, want) in new[] { (FaultPolicies.Standard, 8), (FaultPolicies.Diag, 3), (FaultPolicies.PartyHud, 1), (FaultPolicies.ReviveCost, 3), (FaultPolicies.Dialog, 3) })
                {
                    var g = InModule(28, () => new FaultGate("Qa.Gate." + p.Name, p));
                    TestContext.True(FaultGate.ArmQa(Env("COOP_PROBE", "1", "TC_QA_FAULT", "CoopPartyHud@gate:Qa.Gate." + p.Name)), "armed for " + p.Name);
                    int cycles = 0;
                    while (!g.Tripped && cycles < 1000)
                    {
                        cycles++;
                        try { g.Ok(); } catch (InvalidOperationException) { g.Fail(); }
                    }

                    TestContext.Equal(want, cycles, "cycles until the " + p.Name + " gate trips under TC_QA_FAULT");
                }

                var x = InModule(28, () => new FaultGate("Qa.Gate.X", FaultPolicies.Standard));
                TestContext.True(FaultGate.ArmQa(Env("COOP_PROBE", "1", "TC_QA_FAULT", "CoopPartyHud@gate:qa.gate.x")), "armed with another case");
                bool threw = false;
                try { x.Ok(); } catch (InvalidOperationException) { threw = true; }
                TestContext.True(!threw, "the owner of TC_QA_FAULT matches ordinally (qa.gate.x is not Qa.Gate.X)");
            }
            finally { FaultGate.ArmQa(null); }
        }

        public static void TestTripDecidedOnceUnderConcurrency(TestContext ctx)
        {
            for (int round = 0; round < 20; round++)
            {
                var g = new FaultGate("c", new FaultPolicy("Wide", int.MaxValue, 5000));
                int edges = 0, firsts = 0;
                Parallel.For(0, 8, _ =>
                {
                    for (int i = 0; i < 2000; i++)
                    {
                        g.Fail(out bool first, out bool trip);
                        if (trip) Interlocked.Increment(ref edges);
                        if (first) Interlocked.Increment(ref firsts);
                    }
                });
                TestContext.True(edges == 1 && firsts == 1 && g.Faults == 16000 && g.Tripped, "round " + round + ": one trip edge, one first fault, every fault counted (edges=" + edges + " firsts=" + firsts + " faults=" + g.Faults + ")");
            }
        }

        public static void TestConstructorRefusesBadInput(TestContext ctx)
        {
            foreach (var bad in new Action[] { () => new FaultGate("x", default), () => new FaultGate("", FaultPolicies.Standard), () => new FaultGate(null!, FaultPolicies.Standard) })
            {
                bool threw = false;
                try { bad(); } catch (ArgumentException) { threw = true; }
                TestContext.True(threw, "a gate needs an owner and a policy");
            }

            var g = new FaultGate("Owner.Gate", FaultPolicies.Diag);
            TestContext.True(g.Owner == "Owner.Gate" && g.Policy.Name == "Diag" && !g.Tripped && g.Faults == 0 && g.Consecutive == 0, "properties");
            // the one constructor shape the GATE member map (B2c) pairs old constructors with: (owner, policy object)
            var ctors = typeof(FaultGate).GetConstructors().Select(c => string.Join(",", c.GetParameters().Select(p => p.ParameterType.Name))).ToList();
            TestContext.Equal("String,FaultPolicy", string.Join("|", ctors), "one public constructor taking a policy object");
        }

        // B2 review round 1 (finding "FaultGate cannot support the one-line PadFixGate subclass"): the subclass B7 writes for
        // part 27 (FaultGate.cs header) and, for contrast, one that only hides the property with a field.
        private sealed class PadFixGate : FaultGate
        {
            public new volatile bool Tripped;
            public PadFixGate(string name) : base(name, FaultPolicies.Standard) { }
            protected override void OnTripped() => Tripped = true;
        }

        private sealed class HidingOnly : FaultGate
        {
            public new volatile bool Tripped;
            public HidingOnly(string name) : base(name, FaultPolicies.Standard) { Tripped = false; }
        }

        private sealed class EdgeCounter : FaultGate
        {
            public int Calls;
            public EdgeCounter(FaultPolicy p) : base("edge", p) { }
            protected override void OnTripped() => Interlocked.Increment(ref Calls);
        }

        // The C-side pad probe's read (alpha2-pad probe CoopPadFixProbe.cs:132-135, staged for C by the M1 harness): for a
        // value whose type is named PadFixGate, Faults through GetProperty and Tripped through GetField, as these lines do.
        private static string PadProbe(object v)
        {
            if (v != null && v.GetType().Name == "PadFixGate")
            {
                var g = v.GetType();
                return Convert.ToInt64(g.GetProperty("Faults")!.GetValue(v)) + "/" + (bool)g.GetField("Tripped")!.GetValue(v)!;
            }

            return "not a PadFixGate";
        }

        public static void TestPadProbeReadsTheSubclass(TestContext ctx)
        {
            var hook = typeof(FaultGate).GetMethod("OnTripped", BindingFlags.NonPublic | BindingFlags.Instance);
            TestContext.True(hook != null && hook.IsVirtual && hook.IsFamily && hook.GetParameters().Length == 0, "FaultGate has the protected virtual hook OnTripped()");
            var pad = new PadFixGate("load");
            TestContext.Equal("0/False", PadProbe(pad), "a fresh gate");
            var edges = new List<bool>();
            for (int i = 0; i < 7; i++) edges.Add(pad.FaultEdge());
            TestContext.Equal("7/False", PadProbe(pad), "7 consecutive faults (Standard 8/64)");
            edges.Add(pad.FaultEdge());
            TestContext.True(edges.Count(e => e) == 1 && edges[7], "the old PadFixGate.Fail() shape (FaultEdge): true once, at the 8th fault");
            TestContext.Equal("8/True", PadProbe(pad), "the probe sees the trip through the subclass field");
            TestContext.True(((FaultGate)pad).Tripped && pad.Tripped, "base property and subclass field agree");
            pad.Ok();
            pad.Fail();
            TestContext.Equal("9/True", PadProbe(pad), "a tripped gate stays tripped");
            // the Tripped total path too (Ok after every 7th fault): the field is set by the 64th fault
            var total = new PadFixGate("pad");
            for (int i = 1; i <= 64; i++) { total.Fail(); if (i % 7 == 0) total.Ok(); }
            TestContext.Equal("64/True", PadProbe(total), "the total limit trips the field as well");
            // a subclass that only hides the property is what the probe must never get: it reads a tripped gate as not tripped
            var hiding = new HidingOnly("name");
            for (int i = 0; i < 8; i++) hiding.FaultEdge();
            TestContext.True(((FaultGate)hiding).Tripped && !hiding.Tripped, "without OnTripped the hiding field stays false");
            // the hook runs exactly once, also when threads race for the trip
            for (int round = 0; round < 10; round++)
            {
                var c = new EdgeCounter(new FaultPolicy("Wide", int.MaxValue, 3000));
                Parallel.For(0, 8, _ => { for (int i = 0; i < 1000; i++) c.Fail(); });
                TestContext.True(c.Calls == 1 && c.Tripped, "round " + round + ": OnTripped ran " + c.Calls + " time(s)");
            }
        }

        public static void TestQaGateFaultOnlyWithProbe(TestContext ctx)
        {
            try
            {
                var a = InModule(28, () => new FaultGate("CoopPartyHudRules.Gate", FaultPolicies.PartyHud));
                var b = InModule(28, () => new FaultGate("OtherRules.Gate", FaultPolicies.PartyHud));
                TestContext.True(!FaultGate.ArmQa(Env("TC_QA_FAULT", "CoopPartyHud@gate:CoopPartyHudRules.Gate")), "not armed without COOP_PROBE=1");
                a.Ok();
                TestContext.True(!FaultGate.ArmQa(Env("COOP_PROBE", "1", "TC_QA_FAULT", "CoopPartyHud@frame")), "a frame fault arms no gate");
                a.Ok();
                TestContext.True(FaultGate.ArmQa(Env("COOP_PROBE", "1", "TC_QA_FAULT", "CoopPartyHud@gate:CoopPartyHudRules.Gate")), "armed with COOP_PROBE=1");
                b.Ok();
                // the part's own pattern: try { ...; gate.Ok(); } catch { gate.Fail(); }
                bool tripped = false;
                try { a.Ok(); } catch (InvalidOperationException) { tripped = a.Fail(); }
                TestContext.True(tripped, "Ok() of the named gate throws, the part's catch trips it (PartyHud 1/1)");
                TestContext.True(!b.Tripped && b.Faults == 0, "another gate is untouched");
                TestContext.True(!FaultGate.ArmQa(null), "ArmQa(null) disarms");
                a.Ok();
                // defence in depth: ArmQa itself requires the probe flag, even for a snapshot that carries a gate fault
                var switches = SwitchTable.Read(n => null);
                var modules = Enumerable.Range(1, ModuleTable.Count).Select(switches.Module).ToArray();
                var noProbe = new SwitchSnapshot(modules, null, false, false, null, new QaFault("CoopPartyHud", 28, QaFaultKind.Gate, "CoopPartyHudRules.Gate"), null, new List<string>());
                TestContext.True(!FaultGate.ArmQa(noProbe), "a gate fault without the probe flag is not armed");
                a.Ok();
            }
            finally
            {
                FaultGate.ArmQa(null);
            }
        }

        // M1 B3b: a gate constructed while ModuleHost runs a module's code belongs to that module (FaultGate.EnterModule)
        private static FaultGate InModule(int row, Func<FaultGate> make)
        {
            int previous = FaultGate.EnterModule(row);
            try
            {
                return make();
            }
            finally
            {
                FaultGate.ExitModule(previous);
            }
        }

        // M1 B3b (gap G2-B3-2): TC_QA_FAULT=<Part>@gate:<gate> arms only the gate of that part: another part's gate with the
        // same owner name, and a gate constructed outside every module call, do not throw; the module gate belongs to its row
        public static void TestQaGateFaultArmsOnlyThatPartsGate(TestContext ctx)
        {
            try
            {
                var pad = InModule(27, () => new FaultGate("load", FaultPolicies.Standard));
                var load = InModule(9, () => new FaultGate("load", FaultPolicies.Standard));
                var none = new FaultGate("load", FaultPolicies.Standard);
                TestContext.True(pad.Module == 27 && load.Module == 9 && none.Module == 0, "attribution: " + pad.Module + "/" + load.Module + "/" + none.Module);
                int outer = FaultGate.EnterModule(27);
                int inner = FaultGate.EnterModule(9);
                var nested = new FaultGate("n", FaultPolicies.Standard);
                FaultGate.ExitModule(inner);
                var back = new FaultGate("n", FaultPolicies.Standard);
                FaultGate.ExitModule(outer);
                TestContext.True(nested.Module == 9 && back.Module == 27 && outer == 0 && inner == 27, "scopes nest and restore");
                TestContext.True(FaultGate.ArmQa(Env("COOP_PROBE", "1", "TC_QA_FAULT", "CoopPadFix@gate:load")), "armed");
                TestContext.Equal(27, FaultGate.QaModule, "armed for row 27");
                bool padThrew = false, loadThrew = false, noneThrew = false;
                try { pad.Ok(); } catch (InvalidOperationException) { padThrew = true; }
                try { load.Ok(); } catch (InvalidOperationException) { loadThrew = true; }
                try { none.Ok(); } catch (InvalidOperationException) { noneThrew = true; }
                TestContext.True(padThrew && !loadThrew && !noneThrew, "only CoopPadFix's gate 'load' throws: pad=" + padThrew + " load=" + loadThrew + " none=" + noneThrew);
                var row = ModuleTable.Row(ModuleId.BossOutro);
                var module = FaultGate.ForModule(row);
                TestContext.True(module.Module == 21 && module.Owner == "CoopBossOutroFix" && module.Policy.Name == "Standard", "the module gate: row 21, owner = part name, Standard");
                TestContext.True(FaultGate.ArmQa(Env("COOP_PROBE", "1", "TC_QA_FAULT", "CoopBossOutroFix@gate:CoopBossOutroFix")), "armed for the module gate");
                bool moduleThrew = false;
                try { module.Ok(); } catch (InvalidOperationException) { moduleThrew = true; }
                TestContext.True(moduleThrew, "the module gate's Ok throws");
                FaultGate.ArmQa(null);
                TestContext.Equal(0, FaultGate.QaModule, "disarmed");
            }
            finally
            {
                FaultGate.ArmQa(null);
            }
        }
    }
}
