// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// M1 B4a: the exact-count asserts of the Steam worker's 8 transpiler installs (migration design D-M1-24, B4 row; section 10
// items 4 and 20). tests/offline/Run-OfflineTests.ps1 compiles src.SteamWorker/*.cs (order.tsv order) with TestKit.cs and
// this file in memory, against the DCCM 0Harmony, Newtonsoft.Json and Steamworks.NET of RefDir, and runs the tests in this
// process. Each transpiler of src.SteamWorker/SteamInviteRuntime.cs is called through reflection on a synthetic instruction
// list with exactly the expected number of sites (it must return the rewritten list) and with one site fewer and one more
// (it must throw its own InvalidOperationException; for an expected count of 1 the "fewer" case is 0 sites). SetupTranspiler
// serves four installs (S1/W1 TryCreateLobbyForP2PHost 7, S2/W2 SetCompatibilityLobbyData 6) and takes its target from
// Harmony's __originalMethod; stand-ins below carry the target names and the shapes the transpilers check (the bridge
// local of S7, the signature and string local of S13). TestCountsEqualTranspilersTsv ties the worker's numbers to the
// selfAsserted rows of build/transpilers.tsv; gate G-PATCH ties those to the site counts in TwinCells.dll's IL.
// Nothing here starts Steam: steam_api64 is never called (only MethodInfo objects of Steamworks.NET are used).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Newtonsoft.Json;
using Steamworks;

namespace TwinCells.Tests.Offline
{
    public static class WorkerTranspilerTests
    {
        const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static Type Runtime => typeof(CoopSteamPresenceProposal.SteamInviteRuntime);

        // the 8 installs: id, transpiler, stand-in target, expected sites (port review 2.3; build/worker-targets.tsv)
        static readonly (string Id, string Transpiler, string Target, int Expected)[] Installs =
        {
            ("S1", "SetupTranspiler", "TryCreateLobbyForP2PHost", 7),
            ("S2", "SetupTranspiler", "SetCompatibilityLobbyData", 6),
            ("S6", "StartTranspiler", "TryStart", 1),
            ("S7", "ReaderTranspiler", "ReaderLoopMoveNext", 1),
            ("S12", "InviteTranspiler", "InviteClosure", 1),
            ("S13", "InviteErrorTranspiler", "OpenSteamHostInviteOverlay", 1),
            ("W1", "SetupTranspiler", "TryCreateLobbyForP2PHost", 7),
            ("W2", "SetupTranspiler", "SetCompatibilityLobbyData", 6),
        };

        static MethodBase StandIn(string name) => name switch
        {
            "TryCreateLobbyForP2PHost" or "SetCompatibilityLobbyData" or "SomeOtherLobbyMethod" => typeof(DeadCellsMultiplayerMod.SteamConnect).GetMethod(name, All)!,
            "TryStart" => typeof(DeadCellsMultiplayerMod.SteamP2PWorkerBridge).GetMethod("TryStart", All)!,
            "ReaderLoopMoveNext" => typeof(DeadCellsMultiplayerMod.SteamP2PWorkerBridge).GetMethod("ReaderLoopMoveNext", All)!,
            "InviteClosure" => typeof(DeadCellsMultiplayerMod.SteamConnect).GetMethod("InviteClosure", All)!,
            "OpenSteamHostInviteOverlay" => typeof(DeadCellsMultiplayerMod.LobbySession).GetMethod("OpenSteamHostInviteOverlay", All)!,
            _ => throw new TestFailure("no stand-in " + name),
        };

        // Bind's type fields the transpilers read (EventType: S7; LobbyType: S13), set to the stand-ins
        static void BindStandIns()
        {
            Runtime.GetField("EventType", All)!.SetValue(null, typeof(DeadCellsMultiplayerMod.WorkerEvent));
            Runtime.GetField("LobbyType", All)!.SetValue(null, typeof(DeadCellsMultiplayerMod.LobbySession));
        }

        static MethodInfo Steam(Type t, string name, params Type[] ps) => t.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, ps, null) ?? throw new TestFailure("no " + t.Name + "." + name);

        static string GenericInviteError => (string)Runtime.GetField("GenericInviteError", All)!.GetRawConstantValue()!;

        /// <summary>A body with n sites of what the transpiler counts, between filler instructions it must leave alone.</summary>
        static List<CodeInstruction> Body(string transpiler, int n)
        {
            var list = new List<CodeInstruction> { new CodeInstruction(OpCodes.Nop) };
            for (int i = 0; i < n; i++)
            {
                switch (transpiler)
                {
                    case "SetupTranspiler":
                        // the three counted calls in turn (TryCreateLobbyForP2PHost has SetLobbyJoinable, SetLobbyType, 5 SetLobbyData)
                        var call = (i % 3) switch
                        {
                            0 => Steam(typeof(SteamMatchmaking), "SetLobbyJoinable", typeof(CSteamID), typeof(bool)),
                            1 => Steam(typeof(SteamMatchmaking), "SetLobbyType", typeof(CSteamID), typeof(ELobbyType)),
                            _ => Steam(typeof(SteamMatchmaking), "SetLobbyData", typeof(CSteamID), typeof(string), typeof(string)),
                        };
                        list.Add(new CodeInstruction(OpCodes.Call, call));
                        break;
                    case "StartTranspiler":
                        list.Add(new CodeInstruction(OpCodes.Ldtoken, typeof(DeadCellsMultiplayerMod.SteamWorkerBootstrap)));
                        break;
                    case "ReaderTranspiler":
                        var de = typeof(JsonConvert).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "DeserializeObject" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
                        list.Add(new CodeInstruction(OpCodes.Ldstr, "{}"));
                        list.Add(new CodeInstruction(OpCodes.Call, de.MakeGenericMethod(typeof(DeadCellsMultiplayerMod.WorkerEvent))));
                        break;
                    case "InviteTranspiler":
                        list.Add(new CodeInstruction(OpCodes.Call, Steam(typeof(SteamFriends), "ActivateGameOverlayInviteDialog", typeof(CSteamID))));
                        break;
                    case "InviteErrorTranspiler":
                        list.Add(new CodeInstruction(OpCodes.Ldstr, GenericInviteError));
                        list.Add(new CodeInstruction(OpCodes.Call, typeof(DeadCellsMultiplayerMod.LobbySession).GetMethod("Localize", All)!));
                        break;
                    default:
                        throw new TestFailure("unknown transpiler " + transpiler);
                }

                // a look-alike that must not count: another SteamMatchmaking method, another token, another string
                list.Add(new CodeInstruction(OpCodes.Ldstr, "filler " + i));
                list.Add(new CodeInstruction(OpCodes.Pop));
            }

            list.Add(new CodeInstruction(OpCodes.Call, Steam(typeof(SteamMatchmaking), "GetLobbyOwner", typeof(CSteamID))));
            list.Add(new CodeInstruction(OpCodes.Ldtoken, typeof(DeadCellsMultiplayerMod.WorkerEvent)));
            list.Add(new CodeInstruction(OpCodes.Ret));
            return list;
        }

        /// <summary>Runs one transpiler to the end (it is an iterator: the count check runs after the last item); null =
        /// returned normally (the output in <paramref name="output"/>), else the message of what it threw.</summary>
        static string? Run(string transpiler, List<CodeInstruction> input, MethodBase target, out List<CodeInstruction> output)
        {
            output = new List<CodeInstruction>();
            var m = Runtime.GetMethod(transpiler, All) ?? throw new TestFailure("no transpiler " + transpiler);
            var args = m.GetParameters().Length == 2 ? new object[] { input, target } : new object[] { input };
            try
            {
                foreach (var ci in (IEnumerable<CodeInstruction>)m.Invoke(null, args)!)
                    output.Add(ci);
                return null;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException t && t.InnerException != null ? t.InnerException : ex;
                if (inner is not InvalidOperationException)
                    throw new TestFailure(transpiler + " threw " + inner.GetType().Name + ", not its InvalidOperationException: " + inner.Message);
                return inner.Message;
            }
        }

        static readonly Dictionary<string, string> Messages = new Dictionary<string, string>
        {
            ["SetupTranspiler"] = "Pinned lobby setup sites changed",
            ["StartTranspiler"] = "Pinned worker bootstrap site changed",
            ["ReaderTranspiler"] = "Pinned event parse site changed",
            ["InviteTranspiler"] = "Pinned invite dialog site changed",
            ["InviteErrorTranspiler"] = "Pinned invite error site changed",
        };

        static void CheckInstall(string id, string transpiler, string target, int expected)
        {
            BindStandIns();
            var t = StandIn(target);
            var ok = Run(transpiler, Body(transpiler, expected), t, out var output);
            TestContext.True(ok == null, id + " " + transpiler + " with " + expected + " site(s) threw: " + ok);
            CheckRewritten(id, transpiler, expected, output);
            foreach (var wrong in new[] { expected - 1, expected + 1 })
            {
                var msg = Run(transpiler, Body(transpiler, wrong), t, out _);
                TestContext.Equal(Messages[transpiler], msg, id + " " + transpiler + " with " + wrong + " site(s) (expected " + expected + ")");
            }
        }

        // the exact count still rewrites every site as Alpha2 did
        static void CheckRewritten(string id, string transpiler, int n, List<CodeInstruction> output)
        {
            var own = new Func<string, MethodInfo>(name => Runtime.GetMethod(name, All)!);
            switch (transpiler)
            {
                case "SetupTranspiler":
                    {
                        var targets = output.Where(c => c.opcode == OpCodes.Call && c.operand is MethodInfo m && m.DeclaringType == Runtime).Select(c => ((MethodInfo)c.operand).Name).ToList();
                        TestContext.Equal(n, targets.Count, id + ": rewritten SteamMatchmaking calls");
                        TestContext.True(targets.All(x => x == "CheckedJoinable" || x == "CheckedType" || x == "CheckedData"), id + ": the calls go to CheckedJoinable/CheckedType/CheckedData");
                        TestContext.Equal(1, output.Count(c => c.operand is MethodInfo m && m.DeclaringType == typeof(SteamMatchmaking)), id + ": the uncounted GetLobbyOwner call stays");
                        break;
                    }

                case "StartTranspiler":
                    TestContext.Equal(n, output.Count(c => c.opcode == OpCodes.Ldtoken && c.operand as Type == typeof(CoopSteamPresenceProposal.SteamInviteWorkerBootstrap)), id + ": swapped bootstrap tokens");
                    break;
                case "ReaderTranspiler":
                    TestContext.Equal(n, output.Count(c => c.opcode == OpCodes.Call && c.operand is MethodInfo m && m == own("ObserveEvent")), id + ": ObserveEvent calls inserted");
                    break;
                case "InviteTranspiler":
                    TestContext.Equal(n, output.Count(c => c.opcode == OpCodes.Call && c.operand is MethodInfo m && m == own("CheckedInviteDialog")), id + ": CheckedInviteDialog calls");
                    break;
                case "InviteErrorTranspiler":
                    {
                        bool disabled = CoopSteamPresenceProposal.SteamInviteRuntime.ConnectStringInviteDisabled;
                        TestContext.Equal(disabled ? 0 : n, output.Count(c => c.opcode == OpCodes.Call && c.operand is MethodInfo m && m == own("InviteErrorMessage")), id + ": InviteErrorMessage calls");
                        break;
                    }
            }
        }

        public static void TestS1TryCreateLobbySetupExactly7(TestContext c) => CheckInstall("S1", "SetupTranspiler", "TryCreateLobbyForP2PHost", 7);
        public static void TestS2CompatibilityDataSetupExactly6(TestContext c) => CheckInstall("S2", "SetupTranspiler", "SetCompatibilityLobbyData", 6);
        public static void TestS6StartBootstrapExactly1(TestContext c) => CheckInstall("S6", "StartTranspiler", "TryStart", 1);
        public static void TestS7ReaderEventParseExactly1(TestContext c) => CheckInstall("S7", "ReaderTranspiler", "ReaderLoopMoveNext", 1);
        public static void TestS12InviteDialogExactly1(TestContext c) => CheckInstall("S12", "InviteTranspiler", "InviteClosure", 1);
        public static void TestS13InviteErrorExactly1(TestContext c) => CheckInstall("S13", "InviteErrorTranspiler", "OpenSteamHostInviteOverlay", 1);
        public static void TestW1WorkerTryCreateLobbySetupExactly7(TestContext c) => CheckInstall("W1", "SetupTranspiler", "TryCreateLobbyForP2PHost", 7);
        public static void TestW2WorkerCompatibilityDataSetupExactly6(TestContext c) => CheckInstall("W2", "SetupTranspiler", "SetCompatibilityLobbyData", 6);

        /// <summary>SetupTranspiler on any other target (or none) matches no count: 0, 6, 7 and 8 sites all throw.</summary>
        public static void TestSetupTranspilerOtherTargetThrows(TestContext c)
        {
            foreach (var target in new MethodBase?[] { StandIn("SomeOtherLobbyMethod"), null })
                foreach (var n in new[] { 0, 1, 6, 7, 8 })
                {
                    var msg = Run("SetupTranspiler", Body("SetupTranspiler", n), target!, out _);
                    TestContext.Equal(Messages["SetupTranspiler"], msg, "SetupTranspiler on " + (target?.Name ?? "no target") + " with " + n + " sites");
                }
        }

        /// <summary>The 8 selfAsserted rows of build/transpilers.tsv (slots 15-22, part 18) are exactly the worker's counts:
        /// each row's target name chooses the stand-in, its expected count passes and that count plus one throws.</summary>
        public static void TestCountsEqualTranspilersTsv(TestContext c)
        {
            var path = Path.Combine(c.Need("RepoRoot"), "build", "transpilers.tsv");
            var rows = File.ReadAllLines(path).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal)).Select(l => l.Split('\t')).Where(x => x.Length >= 7 && x[5] == "selfAsserted").ToList();
            TestContext.Equal(8, rows.Count, "selfAsserted rows of build/transpilers.tsv");
            var seen = new List<string>();
            foreach (var r in rows)
            {
                TestContext.Equal("18-SteamInvite", r[1], "slot " + r[0] + " part");
                TestContext.True(r[2].StartsWith("SteamInviteRuntime::", StringComparison.Ordinal), "slot " + r[0] + " transpiler " + r[2]);
                var transpiler = r[2].Substring("SteamInviteRuntime::".Length);
                var name = r[3].Substring(r[3].LastIndexOf("::", StringComparison.Ordinal) + 2);
                name = name.Substring(0, name.IndexOf('('));
                var install = Installs.Where(i => i.Transpiler == transpiler && (transpiler != "SetupTranspiler" || i.Target == name)).ToList();
                TestContext.True(install.Count > 0, "slot " + r[0] + ": " + transpiler + " on " + name + " is no worker install");
                int expected = int.Parse(r[4], System.Globalization.CultureInfo.InvariantCulture);
                TestContext.Equal(install[0].Expected, expected, "slot " + r[0] + " expected count against the worker install " + install[0].Id);
                CheckInstall("slot " + r[0], transpiler, install[0].Target, expected);
                seen.Add(transpiler + "/" + install[0].Target);
            }

            TestContext.SameItems(Installs.Select(i => i.Transpiler + "/" + i.Target), seen, "the selfAsserted rows cover the 8 installs (S1/W1 and S2/W2 share target and count)");
        }
    }
}

// Stand-ins for the TwinCells.dll types the transpilers check by name or by reference (only in this test assembly).
namespace DeadCellsMultiplayerMod
{
    public static class SteamWorkerBootstrap
    {
    }

    public sealed class WorkerEvent
    {
    }

    public static class SteamConnect
    {
        public static void TryCreateLobbyForP2PHost() { }

        public static void SetCompatibilityLobbyData() { }

        public static void SomeOtherLobbyMethod() { }

        public static void InviteClosure() { }
    }

    public sealed class SteamP2PWorkerBridge
    {
        public static void TryStart() { }

        // S7: ReaderTranspiler needs exactly one local of type SteamP2PWorkerBridge in its target's body
        public static void ReaderLoopMoveNext()
        {
            var bridge = new SteamP2PWorkerBridge();
            GC.KeepAlive(bridge);
        }
    }

    public static class LobbySession
    {
        public static string Localize(string text) => text;

        // S13: InviteErrorTranspiler checks static, void, one dc.pr.TitleScreen parameter and a string local 1
        public static void OpenSteamHostInviteOverlay(dc.pr.TitleScreen screen)
        {
            object first = screen;
            string second = Localize(first.ToString() ?? string.Empty);
            GC.KeepAlive(second);
        }
    }
}

namespace dc.pr
{
    public sealed class TitleScreen
    {
    }
}
