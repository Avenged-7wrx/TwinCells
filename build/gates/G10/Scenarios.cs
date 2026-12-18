// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G10 scenarios (migration design section 3 row G10 with the six scenarios of revision 2; infra.md 3.2.4; tests-matrix 2.1:
// the Alpha2 HostLifecycle scenarios that stay, ported to ModuleHost, plus the new ones). Each scenario names what it
// stands for; the Alpha2 id is given where one exists.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using HarmonyLib;
using TwinCells.Diagnostics;
using TwinCells.Difficulty;
using TwinCells.Platform;
using static TwinCells.Tests.Parts.G10.Harness;

namespace TwinCells.Tests.Parts.G10
{
    public static class Scenarios
    {
        // Each ReceiptRig measures the full and added cost of its hooks after its own warmup.
        internal static IEnumerable<(string Id, Action<Sc> Body)> ReceiptCases()
        {
            yield return ("dualsense-pickups", DualSenseLiveCases.PickupCues);
            yield return ("dualsense-counters", DualSenseLiveCases.CounterCues);
            yield return ("dualsense-flask", DualSenseLiveCases.FlaskCues);
            yield return ("dualsense-traversal", DualSenseLiveCases.Traversal);
            yield return ("dualsense-states", DualSenseLiveCases.States);
            yield return ("dualsense-contacts", DualSenseLiveCases.Contacts);
            yield return ("dualsense-channels", DualSenseLiveCases.Channels);
            yield return ("dualsense-encounters", DualSenseLiveCases.Encounters);
            yield return ("dualsense-warnings", DualSenseLiveCases.Warnings);
            yield return ("dualsense-partners", DualSenseLiveCases.Partners);
            yield return ("dualsense-intro", DualSenseLiveCases.Intro);
            yield return ("dualsense-trade", DualSenseLiveCases.Trade);
            yield return ("dualsense-weather", DualSenseLiveCases.Weather);
        }

        public static IEnumerable<(string Id, Action<Sc> Body)> All()
        {
            yield return ("order", Order);
            yield return ("guide-default-switch", GuideDefaultSwitch);
            foreach (var r in SwitchTable.Rows)
            {
                var row = r;
                yield return ("switch-" + row.Part + "-" + row.Canonical, sc => Switch(sc, row.Number, row.Canonical, null));
                foreach (var a in row.Aliases)
                {
                    var alias = a;
                    yield return ("switch-" + row.Part + "-" + alias, sc => Switch(sc, row.Number, alias, row.Canonical));
                }
            }

            yield return ("all-off-" + SwitchTable.AllCanonical, sc => AllOff(sc, SwitchTable.AllCanonical, false));
            yield return ("all-off-" + SwitchTable.AllAlias, sc => AllOff(sc, SwitchTable.AllAlias, true));
            yield return ("switch-values", SwitchValues);
            yield return ("notes-retired", NotesRetired);
            yield return ("notes-qa", NotesQa);
            yield return ("notes-qa-alias", NotesQaAlias);
            yield return ("fail-init-first", FailInitFirst);
            yield return ("fail-ctor-field", sc => FailCreate(sc, 13, SpecialCreates.FieldThrow, "stub field initializer failed"));
            yield return ("fail-cctor", sc => FailCreate(sc, 30, SpecialCreates.CctorThrow, "stub static constructor failed"));
            yield return ("fail-ctor-body", sc => FailCreate(sc, 3, SpecialCreates.CtorThrow, "stub constructor body failed"));
            yield return ("fail-unwrap", FailUnwrap);
            yield return ("fail-deferred-part", FailDeferredPart);
            yield return ("fail-frame-part", FailFramePart);
            yield return ("fail-csf", FailCsf);
            yield return ("fail-csf-rollback-incomplete", FailCsfRollbackIncomplete);
            yield return ("fault-csf", FaultCsf);
            // fail-after for every module (infra 3.2.4 "fail-after per module with complete rollback"; Alpha2 fault-other)
            foreach (var r in SwitchTable.Rows)
            {
                int n = r.Number;
                yield return ("fault-" + r.Part, sc => FaultAfter(sc, SwitchTable.QaFailAfterName, n));
            }

            yield return ("fault-alias", sc => FaultAfter(sc, SwitchTable.QaFailAfterAlias, 1));
            yield return ("fault-no-probe", FaultNoProbe);
            yield return ("gate-consecutive", GateConsecutive);
            yield return ("gate-total", GateTotal);
            yield return ("gameinit-throw", GameInitThrow);
            yield return ("frame-state", FrameState);
            yield return ("dualsense-boundaries", DualSenseCases.Boundaries);
            yield return ("dualsense-live2", DualSenseLiveCases.Run);
            yield return ("dualsense-live3", DualSenseLiveCases.Live3);
            yield return ("dualsense-live4", DualSenseLiveCases.Live4);
            yield return ("dualsense-live5", DualSenseLiveCases.Live5);
            yield return ("dualsense-live6", DualSenseLiveCases.Live6);
            yield return ("dualsense-motion", DualSenseLiveCases.Motion);
            yield return ("dualsense-sound", DualSenseLiveCases.SoundHaptics);
            yield return ("dualsense-catalogue", DualSenseLiveCases.Catalogue);
            yield return ("dualsense-doors", DualSenseLiveCases.Doors);
            yield return ("dualsense-lifts", DualSenseLiveCases.Lifts);
            yield return ("dualsense-world", DualSenseLiveCases.WorldCues);
            foreach (var receipt in ReceiptCases())
                yield return receipt;
            yield return ("dualsense-late-world", DualSenseLiveCases.LateWorld);
            yield return ("qa-frame", QaFrame);
            yield return ("qa-frame-refused", sc => QaRefused(sc, "CoopDiag@frame", "CoopDiag has no frame forwarding"));
            yield return ("qa-gameinit", QaGameInit);
            yield return ("qa-gameinit-refused", sc => QaRefused(sc, "CoopSyncFixes@gameinit", "CoopSyncFixes has no game-init event"));
            yield return ("qa-gate-part", QaGatePart);
            yield return ("qa-gate-module", QaGateModule);
            yield return ("qa-stall", QaStall);
            yield return ("present-earlier", PresentEarlier);
            yield return ("typeload-create", TypeLoadCreate);
            yield return ("create-null", sc => FailCreate(sc, 6, SpecialCreates.ReturnsNull, "Create returned no module"));
            yield return ("shape-mismatch", ShapeMismatch);
            yield return ("after-rollback-throws", AfterRollbackThrows);
            yield return ("transpiler-count-ok", TranspilerCountOk);
            yield return ("transpiler-count-mismatch", TranspilerCountMismatch);
            yield return ("transpiler-count-missing", TranspilerCountMissing);
            yield return ("transpiler-no-row", TranspilerNoRow);
            yield return ("transpiler-rerun-foreign", TranspilerRerunForeign);
            yield return ("transpiler-rerun-rollback", TranspilerRerunRollback);
            yield return ("transpiler-gameinit-after-commit", TranspilerGameInitAfterCommit);
            yield return ("transpiler-per-target", TranspilerPerTarget);
            yield return ("transpiler-chain-csf", TranspilerChainCsf);
            yield return ("adoption", sc => Adoption(sc, false));
            yield return ("adoption-rollback", sc => Adoption(sc, true));
            yield return ("counter-transparent", CounterTransparent);
            yield return ("counter-per-target", CounterPerTarget);
            yield return ("counters-disabled", CountersDisabled);
            yield return ("counter-files", sc => CounterFiles(sc, true));
            yield return ("counter-files-no-probe", sc => CounterFiles(sc, false));
            yield return ("late-install", LateInstall);
            yield return ("takeover", Takeover);
            yield return ("proxy-member-module", ProxyMemberModule);
            yield return ("proxy-member-core", EntryCalls);
            yield return ("file-pin-mismatch", FilePinMismatch);
            yield return ("file-pins-real", FilePinsReal);
            yield return ("build-data", BuildData);
            yield return ("install-once", sc => InstallOnce(sc, false));
            yield return ("install-once-switch", sc => InstallOnce(sc, true));
            yield return ("subset", Subset);
            yield return ("module-log", ModuleLog);
            yield return ("host-error", HostError);
            yield return ("hookhub-misuse", HookHubMisuse);
            yield return ("gate-sink", GateSink);
            // M1 B3 fixes round 1 (verifier findings): host and journal paths no scenario reached, the late MISMATCH, the
            // unattributed QA gate and the receiver order of the real DCCM EventSystem (Q14)
            yield return ("gate-in-create", GateInCreate);
            yield return ("gameinit-reentrant", GameInitReentrant);
            yield return ("gameinit-adopt-then-throw", GameInitAdoptThenThrow);
            yield return ("remove-twice-added", RemoveTwiceAdded);
            yield return ("foreign-late-during-tx", ForeignLateDuringTx);
            yield return ("transpiler-adopted-unreported", TranspilerAdoptedUnreported);
            yield return ("late-mismatch", LateMismatch);
            // M1 B11a: part 20 with its real code (B11pre-14, gap G3-B11-1): T1 with CoopSyncFixes present (R11-R13 typed), the late
            // MISMATCH of OptHost's own end-init install, and the not-built line now that the code table builds every row
            yield return ("opt-csf-present", OptCsfPresent);
            yield return ("opt-late-mismatch", OptLateMismatch);
            yield return ("not-built-row", NotBuiltRow);
            yield return ("not-built-row-switched-off", NotBuiltRowSwitchedOff);// M1 B12a (gap G11-B12-7)
            // M1 B11b (gap G10-B11-1): CoopSyncFixes' IRollbackAware.AfterRollback and TryGetClientTicket on the real part
            yield return ("csf-rollback-ticket", CsfRollbackTicket);
            yield return ("qa-gate-unattributed", QaGateUnattributed);
            yield return ("gameinit-receiver-order", GameInitReceiverOrder);
            // M1 B3 fixes round 2 (verifier findings): gate attribution in the other three module calls, the gate of another
            // module's call, the all-off QA files, the uninstall bookkeeping of a shared target and of a re-patch, and the
            // post-install wiring of Install(ModBase)
            yield return ("gate-in-frame", GateInFrame);
            yield return ("gate-in-gameinit", GateInGameInit);
            yield return ("gate-in-afterrollback", GateInAfterRollback);
            yield return ("qa-gate-cross-module", QaGateCrossModule);
            yield return ("all-off-probe-files", AllOffProbeFiles);
            yield return ("unpatch-own-owner-shared-target", UnpatchOwnOwnerSharedTarget);
            yield return ("unpatch-then-repatch", UnpatchThenRepatch);
            yield return ("wire-after-install", WireAfterInstall);
            // M1 B5a: HookHub's breadcrumb patches (migration design 1.4 rule 4; HookHub.Breadcrumbs.cs) on stand-in rows
            yield return ("breadcrumb-patches", sc => BreadcrumbStub(sc, "on"));
            yield return ("breadcrumb-off", sc => BreadcrumbStub(sc, "off"));
            yield return ("breadcrumb-failed", sc => BreadcrumbStub(sc, "fail"));
            yield return ("breadcrumb-resolver", sc => BreadcrumbStub(sc, "resolver"));
            yield return ("difficulty-hp-boundaries", DifficultyHpBoundaries);
            yield return ("difficulty-damage-boundaries", DifficultyDamageBoundaries);
            yield return ("difficulty-hook-fault", DifficultyHookFault);
            yield return ("log-grammar", _ => { });
        }

        private static void DifficultyDamageBoundaries(Sc sc)
        {
            MethodInfo HookMethod(string name) => typeof(CoopDifficultyHooks).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
            int Subscriptions(string install) => Il.Read(HookMethod(install)).Count(i => i.Method?.Name == "AddEvent");
            int health = Subscriptions("InstallHealthHooks");
            int summons = Subscriptions("InstallMushroomHook");
            int damage = Subscriptions("InstallDamageHook");
            // P14 adds the two world snapshot hooks to the eleven health and spawn hooks.
            sc.Equal(13, health, "host health writers, spawn boundaries and world snapshots");
            var healthBody = Il.Read(HookMethod("InstallHealthHooks"));
            foreach (string handler in new[] { "WriteWorldHealth", "ReadWorldHealth" })
                sc.Equal(1, healthBody.Count(i => i.Method?.Name == handler), "one host snapshot handler for " + handler);
            sc.Equal(1, summons, "one non-mob summon hook on each peer with host scaling");
            sc.Equal(1, damage, "one Hard damage hook");
            foreach (var (level, host, client) in new[]
            {
                (CoopDifficulty.Easy, 0, 0), (CoopDifficulty.Normal, 14, 1), (CoopDifficulty.Hard, 15, 2),
            })
            {
                int damageCount = CoopDifficultyHooks.NeedsDamageHook(level) ? damage : 0;
                int summonCount = CoopDifficultyRules.Hp(level) != 1.0 ? summons : 0;
                sc.Equal(host, (CoopDifficultyHooks.NeedsHealthHooks(level, true) ? health : 0) + summonCount + damageCount, level + " host install count");
                sc.Equal(client, summonCount + damageCount, level + " client install count when host HP arrives");
            }
            var body = Il.Read(HookMethod("AfterComputeReduceMul"));
            int original = body.FindIndex(i => i.Method?.Name == "Invoke" && i.Method.DeclaringType?.Name == "orig_computeReduceMul");
            int select = body.FindIndex(i => i.Method?.Name == "ScaleDamage");
            sc.True(original >= 0 && select > original, "original attack reduction is computed first");
            var scale = Il.Read(HookMethod("ScaleDamage"));
            sc.True(scale.Any(i => i.Method?.Name == "get_hero"), "selects the live Game hero");
            sc.True(scale.Any(i => i.Field?.Name == "me"), "uses the cached ModEntry hero as fallback");
            var end = Il.Read(HookMethod("EndRun"));
            int remove = end.FindIndex(i => i.Method?.Name == "Remove");
            sc.True(remove >= 0 && end.FindIndex(i => i.Method?.Name == "Restore") > remove,
                "EndRun removes the handler before restoring the pinned dispatcher redirect");
        }

        private static void DifficultyHpBoundaries(Sc sc)
        {
            var lobby = typeof(DeadCellsMultiplayerMod.ModEntry).Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
            List<Il.Ins> Body(string name) => Il.Read(lobby.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!);
            int Call(List<Il.Ins> body, string name) => body.FindIndex(i => i.Method?.Name == name);
            var continued = Body("ContinueHostRun");
            int offer = Call(continued, "PrepareHostDifficultyLaunch");
            int start = Call(continued, "StartHostServerOnly");
            int resolve = Call(continued, "ResolveContinueDifficulty");
            int begin = Call(continued, "BeginHostRun");
            sc.True(offer >= 0 && resolve > offer && start > resolve && begin > start &&
                Call(continued, "TryLaunchContinue") > begin,
                "R6 Continue validates consent and saved difficulty before starting the network and loading the first level");
            sc.True(Call(Body("BuildHostRunLaunchDescriptor"), "BeginHostRun") >= 0, "host new run applies preset");
            var stored = Body("ResolveContinueDifficulty");
            sc.True(Call(stored, "GetRunOptions") >= 0 && Call(stored, "get_CoopDifficulty") >= 0 &&
                Call(stored, "ResolveLevel") >= 0, "R6 Continue uses slot metadata or Pair HEAD");
            var io = lobby.Assembly.GetType("TwinCells.Pairs.PairNativeIO", true)!;
            var checkpoint = Il.Read(io.GetMethod("Save", BindingFlags.Static | BindingFlags.NonPublic)!);
            sc.True(Call(checkpoint, "get_Run") >= 0 && Call(checkpoint, "get_RunMode") >= 0, "R8 checkpoint stores the active profile");
            var changed = Body("NotifyDifficultyOptionsChanged");
            sc.True(Call(changed, "set_CoopDifficultyPreference") < 0 && Call(Body("CycleLobbyDifficulty"),
                "set_CoopDifficultyPreference") >= 0, "R11 only the host selector writes the preference");
            foreach (string name in new[] { "MainMenuHook", "StartNetwork", "StartHostServerOnly" })
                sc.True(Call(Body(name), "EndRun") >= 0, "R15 end point: " + name);
            // M2 BETA1 B1: the menu stop has one teardown owner (StopNetworkFromMenu => EndNetworkSession(Menu), m2-int8), so its
            // end point is EndNetworkSession: the run ends after the pair notice and before the node is released.
            var teardown = Body("EndNetworkSession");
            int notice = Call(teardown, "NotifyPairBeforeExit"), ended = Call(teardown, "EndRun"), released = Call(teardown, "ReleaseSessionOwner");
            sc.True(Call(Body("StopNetworkFromMenu"), "EndNetworkSession") >= 0 && notice >= 0 && ended > notice && released > ended,
                "R15 end point: StopNetworkFromMenu through EndNetworkSession (pair notice, EndRun, node release)");
            sc.True(Call(Body("ResetLobbyLaunchStateLocked"), "EndRun") < 0, "R15 lobby reset retains run");
            sc.True(Call(Body("NotifyRemoteDisconnected"), "EndRun") < 0, "R15 disconnect countdown retains run");
            var hostOnly = Body("StartHostServerOnly");
            sc.True(Call(hostOnly, "PrepareLobbyForNewNetworkSession") < Call(hostOnly, "EndRun"), "R15 live-host branch precedes new-node EndRun");

            foreach (var level in new[] { CoopDifficulty.Easy, CoopDifficulty.Normal, CoopDifficulty.Hard })
            {
                sc.Equal(level != CoopDifficulty.Easy, CoopDifficultyHooks.NeedsHealthHooks(level, host: true), level + " host HP hooks");
                sc.True(!CoopDifficultyHooks.NeedsHealthHooks(level, host: false), level + " client HP hooks");
            }
            sc.Env[SwitchTable.DifficultyOffName] = "1";
            sc.Install(19);
            sc.True(CoopDifficultyHooks.UseLegacyHp, "difficulty kill switch selects the player-count HP control");
            sc.Equal(0, HookHub.InstallLines().Count(l => l.StartsWith(((int)ModuleId.Difficulty).ToString() + "\t", StringComparison.Ordinal)), "no difficulty hooks in a control process");
        }

        private static void DifficultyHookFault(Sc sc)
        {
            sc.Env[SwitchTable.ProbeName] = "1";
            sc.Env[SwitchTable.QaFaultName] = "Difficulty@gate:Difficulty";
            sc.Install(19, 22);
            var gate = CoopDifficultyHooks.Gate;
            var sink = gate.Sink;
            gate.Sink = line => sc.GateLines.Add("gate:" + line);
            CoopDifficultyHooks.Session.BeginRun(CoopDifficulty.Normal, 0, "new");
            int vanilla = 0;
            try
            {
                var hook = typeof(CoopDifficultyHooks).GetMethod("AfterMobInitLife", BindingFlags.Static | BindingFlags.NonPublic)!;
                var originalType = hook.GetParameters()[0].ParameterType;
                var parameters = originalType.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
                Action original = () => vanilla++;
                var standIn = Expression.Lambda(originalType, Expression.Invoke(Expression.Constant(original)), parameters).Compile();
                object?[] args = { standIn, null, 30.0, null };
                hook.Invoke(null, args);
                hook.Invoke(null, args);
                sc.Equal(2, vanilla, "vanilla initLife still runs once on each call");
                sc.True(gate.Tripped && gate.Faults == 1, "injected fault trips difficulty alone on the first hook");
                sc.One(sc.GateLines, "^gate:Difficulty fault; part switched off for this session: QA fault injection:", "difficulty fault is logged");
                CoopDifficultyHooks.EndRun("title");
                CoopDifficultyHooks.Session.BeginRun(CoopDifficulty.Hard, 0, "new");
                var damage = typeof(CoopDifficultyHooks).GetMethod("AfterComputeReduceMul", BindingFlags.Static | BindingFlags.NonPublic)!;
                var damageOriginal = damage.GetParameters()[0].ParameterType;
                var damageParams = damageOriginal.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
                var vanillaDamage = Expression.Lambda(damageOriginal, Expression.Constant(0.75), damageParams).Compile();
                sc.Equal(0.75, (double)damage.Invoke(null, new object?[] { vanillaDamage, null, null, null })!,
                    "Hard returns the original factor with the difficulty gate tripped");
                ModuleHost.Frame(0.016);
                sc.Equal(ModuleState.Installed, ModuleHost.StateOf(ModuleId.SyncFixes), "link module remains installed");
                sc.Equal(1, World.Entries[22]!.FrameCalls, "unrelated frame module still runs");
            }
            finally
            {
                gate.Sink = sink;
                CoopDifficultyHooks.EndRun("stop-network");
            }
        }

        // ------------------------------------------------------------ breadcrumbs (M1 B5a)
        // A breadcrumb row of module 1 on its stub target T01 (prefix p0.test.enter, finalizer p0.test.exit) and one of module
        // 2 on that same target (never installed: module 2 patches T02). "on": module 1's line counts breadcrumbs=2 apart
        // from harmony=1, module 2's line has none; a call of T01 marks the enter step, then the exit step (the finalizer
        // after the original), the prefix runs before the module's own prefix, the install list flags both records
        // breadcrumb, and the module's rollback removes them (3/3 steps) so a later call marks nothing. "off": module 1
        // switched off: no part patch and no breadcrumb patch on T01. "fail": module 1 throws after its patch: the rollback
        // removes the breadcrumb records too (3/3 steps). "resolver": a typed resolver that throws fails the module with the
        // msg.breadcrumb-patch text, after its own prefix (rolled back, 1/1 step).
        private static void BreadcrumbStub(Sc sc, string mode)
        {
            var t1 = Targets.Of(1);
            sc.Overrides.BreadcrumbRows = mode == "resolver"
                ? new[] { new BreadcrumbRow(ModuleId.CorpseRotation, () => throw new MissingMemberException("stub resolver"), "p0.test.enter", null) }
                : new[] { new BreadcrumbRow(ModuleId.CorpseRotation, HookHub.TargetKey(t1), "p0.test.enter", "p0.test.exit"), new BreadcrumbRow(ModuleId.DeadCamera, HookHub.TargetKey(t1), "p0.test.enter", null) };
            if (mode == "off")
                sc.Env["TC_CORPSE_ROTATION_DISABLE"] = "1";
            if (mode == "fail")
                World.PlanFor(1).AfterInit = e => throw new InvalidOperationException("stub fails after its patch");
            sc.Install(1, 2);
            var row2 = "^" + P(2) + " " + Ver(2) + " installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$";
            string row1 = mode switch
            {
                "on" => "^" + P(1) + " " + Ver(1) + " installed in \\d+ ms: harmony=1 transpilers=0 breadcrumbs=2 hooks=0 adopted=0$",
                "off" => Off(1, "TC_CORPSE_ROTATION_DISABLE", null),
                "fail" => "^" + P(1) + " " + Ver(1) + " failed: stub fails after its patch; rollback complete \\(3/3 steps\\)$",
                _ => "^" + P(1) + " " + Ver(1) + " failed: " + P(1) + ": breadcrumb patch on " + Regex.Escape(HookHub.TargetKey(t1)) + ": stub resolver; rollback complete \\(1/1 steps\\)$",
            };
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [1] = row1, [2] = row2 }, new[] { 1, 2 }));
            sc.True(!Patched(Targets.Of(2), HookHub.BreadcrumbOwner), "module 2's row names T01, which module 2 never patches: no breadcrumb patch on T02");
            if (mode != "on")
            {
                sc.True(!Patched(t1), "module 1 " + mode + ": nothing on T01 (no part patch, no breadcrumb patch)");
                sc.Equal(5 + 1, (int)t1.Invoke(null, new object[] { 5 })!, "T01 runs unpatched");
                sc.True(LastStep.Current.IsEmpty, "no breadcrumb mark: " + LastStep.Current.Step);
                return;
            }

            // M1 B6a (gap G5-B6-1): OwnersOn sorts the owners by name, so it shows which prefixes are on T01, not their order
            sc.Seq(new[] { HookHub.BreadcrumbOwner, World.OwnerOf(1) }, OwnersOn(t1, "prefix"), "the breadcrumb prefix and the module's own prefix are on T01");
            sc.Seq(new[] { HookHub.BreadcrumbOwner }, OwnersOn(t1, "finalizer"), "the breadcrumb finalizer");
            sc.Equal(2, HookHub.InstallLines().Count(l => l.StartsWith("01\t", StringComparison.Ordinal) && l.EndsWith("\tbreadcrumb", StringComparison.Ordinal)), "two install-list rows of module 1 flagged breadcrumb");
            sc.Equal(5 + 1, (int)t1.Invoke(null, new object[] { 5 })!, "T01 still returns its value (the marks change nothing)");
            var crumb = LastStep.Current;
            sc.True(crumb.Step == "p0.test.exit" && crumb.IsExit && crumb.Seq == 2, "enter then exit: last step " + crumb.Step + " exit=" + crumb.IsExit + " seq=" + crumb.Seq);
            sc.Equal(1, World.Hits[1], "the module's own prefix ran once");
            // the run order (G5-B6-1): when the module's own prefix ran, the breadcrumb prefix (Priority.First) had already marked
            // p0.test.enter, the first mark of the scenario, and the finalizer's exit mark came after it
            sc.Seq(new[] { "1:p0.test.enter:1" }, World.HitSteps, "the breadcrumb prefix (Priority.First) runs before the module's own prefix");
            var rb = HookHub.Rollback(ModuleId.CorpseRotation);
            sc.True(rb.Complete && rb.Steps == 3 && rb.Done == 3, "module 1 rolls back its prefix and both breadcrumb records: " + rb.Text);
            sc.True(!Patched(t1), "nothing left on T01");
            t1.Invoke(null, new object[] { 5 });
            sc.Equal(2L, LastStep.Current.Seq, "no mark after the rollback");
        }

        private static readonly int[] FrameRows = { 18, 19, 21, 22, 27, 31 };

        private static ModuleState State(int row) => ModuleHost.StateOf((ModuleId)row);

        private static bool Present(int row) => ModuleHost.Present((ModuleId)row);

        private static int Call(MethodBase target, int x) => (int)target.Invoke(null, new object[] { x })!;

        private static string K(MethodBase m) => Regex.Escape(HookHub.TargetKey(m));

        private static string MK(Type t, string name) => Regex.Escape(HookHub.MethodKey(t.GetMethod(name)!));

        /// <summary>The summary of a run of default stubs with some rows off, failed or changed.</summary>
        private static string Sum(int[]? off = null, int[]? failed = null, int harmonyDelta = 0, int transpilers = 0, int hooks = 0, int adopted = 0, int rerun = 0, bool incomplete = false, int[]? rows = null)
        {
            var listed = rows ?? Enumerable.Range(1, ModuleTable.Count).ToArray();
            off ??= Array.Empty<int>();
            failed ??= Array.Empty<int>();
            var on = listed.Where(n => !off.Contains(n) && !failed.Contains(n)).ToList();
            int deferred = on.Count(n => n == 16);
            return Summary(on.Count - deferred, deferred, off.Length, failed.Length, 0, on.Count + harmonyDelta, transpilers, hooks, adopted, rerun, incomplete);
        }

        private static List<string> Notes(Sc sc) => sc.Modules().Where(l => l.Contains(" ignored") || l.StartsWith("QA armed: ", StringComparison.Ordinal) || l.Contains(" accepted: ")).ToList();

        // ------------------------------------------------------------ order (Alpha2: order)
        private static void Order(Sc sc)
        {
            sc.Install();
            ExpectStart(sc);
            var m = sc.Modules();
            sc.Equal(ModuleTable.Count + 2, m.Count, "start line, one terminal per module, summary");
            ExpectTerminals(sc, Defaults());
            ExpectSummary(sc, Sum());
            sc.True(m.Count > 0 && m[m.Count - 1].StartsWith("summary:", StringComparison.Ordinal), "the summary is the last line");
            sc.Seq(Enumerable.Range(1, ModuleTable.Count), World.CreateOrder, "Create in module table order");
            sc.Seq(Enumerable.Range(1, ModuleTable.Count), World.InitOrder, "Initialize in module table order");
            sc.Equal(0, sc.Hub().Count, "no HookHub line");
            for (int n = 1; n <= ModuleTable.Count; n++)
            {
                sc.Equal(n == 16 ? ModuleState.Deferred : ModuleState.Installed, State(n), "state of row " + n);
                sc.True(Present(n), "row " + n + " present");
                sc.True(Patched(Targets.Of(n), World.OwnerOf(n)), "row " + n + " patched its target with its own owner");
                sc.Equal(n + 5, Call(Targets.Of(n), 5), "row " + n + " target result unchanged");
                sc.Equal(1, World.Hits[n], "row " + n + " counted prefix ran once");
                sc.Equal(1L, PatchCounters.Read(n), "row " + n + " counter");
                sc.True(PatchCounters.IsInstalled(n, PatchCounters.Single), "row " + n + " counter marked installed");
            }

            ModuleHost.Frame(0.016);
            ModuleHost.Frame(0.016);
            sc.Seq(FrameRows.Concat(FrameRows), World.FrameOrder, "frame forwarding: the six frame rows in table order, every frame");
            ModuleHost.GameInit();
            m = sc.Modules();
            sc.One(m, "^game init: deferred=1$", "the game-init delivery line");
            sc.One(m, "^CoopShrineDeathFix installed at game init in \\d+ ms: harmony=2 transpilers=0 hooks=0 adopted=0$", "the game-init install");
            sc.Equal(ModuleState.Installed, State(16), "row 16 installed at game init");
            sc.Equal(4, Call(Targets.Named("G16"), 20), "game-init target result");
            sc.Equal(1, World.GameInitHits, "game-init patch ran");
            sc.Seq(new[] { 16 }, World.GameInitOrder, "OnGameInit for the deferred row only");
            sc.Equal(ModuleTable.Count + 2, HookHub.InstallLines().Count, "install list: header and one record per module plus game init");
        }

        // ------------------------------------------------------------ switches (Alpha2: switch-<part>, pack-off, switch-values)
        private static void GuideDefaultSwitch(Sc sc)
        {
            const int row = (int)ModuleId.CoopGuide;
            const string killSwitch = "TC_GUIDE_DISABLE";
            int initialized = 0, frames = 0;
            var table = ModuleTable.Rows.Select(r => r.Id == ModuleId.CoopGuide
                ? r.WithCreate(ctx => new ModuleInstance(new object(), () => initialized++, frame: dt => frames++))
                : r).ToList();

            sc.Install(table, row);
            ExpectStart(sc, 1);
            sc.Equal(ModuleState.Installed, State(row), "the guide installs with default switches");
            ModuleHost.Frame(0.1);
            sc.Equal(1, initialized, "default guide initializes once");
            sc.Equal(1, frames, "default guide receives a frame");

            sc.Env[killSwitch] = "1";
            sc.Install(table, row);
            ExpectStart(sc, 1);
            sc.One(sc.Modules(), Off(row, killSwitch, null), "the killed guide has one switch-off line");
            sc.Equal(ModuleState.Off, State(row), "the guide kill switch stops install");
            ModuleHost.Frame(0.1);
            sc.Equal(1, initialized, "a killed guide never initializes");
            sc.Equal(1, frames, "a killed guide receives no frame");
        }

        private static void Switch(Sc sc, int row, string var, string? canonical)
        {
            sc.Env[var] = "1";
            sc.Install();
            ExpectStart(sc);
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [row] = Off(row, var, canonical) }));
            ExpectSummary(sc, Sum(off: new[] { row }));
            sc.True(!World.CreateOrder.Contains(row), "a switched-off module is never created");
            sc.True(!Patched(Targets.Of(row)), "no patch on its target");
            sc.Equal(row + 1, Call(Targets.Of(row), 1), "its target runs unpatched");
            sc.Equal(0, World.Hits[row], "its counted prefix never ran");
            sc.True(!PatchCounters.IsInstalled(row, PatchCounters.Single), "its counter is not installed");
            sc.Equal(ModuleState.Off, State(row), "state Off");
            sc.True(!Present(row), "not present");
            sc.Equal(0, Notes(sc).Count, "no notes");
            ModuleHost.Frame(0.1);
            sc.Seq(FrameRows.Where(n => n != row), World.FrameOrder, "frame forwarding without the switched-off row");
        }

        private static void AllOff(Sc sc, string var, bool alias)
        {
            sc.Env[var] = "1";
            sc.Install();
            var m = sc.Modules();
            sc.Equal(2, m.Count, "the start line and the all-off line only: " + string.Join(" | ", m));
            ExpectStart(sc);
            sc.True(m.Count > 1 && m[1] == "all modules switched off by " + var + (alias ? " (alias of TC_MODULES_DISABLE)" : ""), "all-off line: " + (m.Count > 1 ? m[1] : "<none>"));
            sc.Equal(0, World.CreateOrder.Count, "no module created");
            sc.Equal(0, Harmony.GetAllPatchedMethods().Count(m => Patched(m)), "no patch at all");
            for (int n = 1; n <= ModuleTable.Count; n++)
                sc.True(State(n) == ModuleState.Off && !Present(n), "row " + n + " off");
            ModuleHost.Frame(0.1);
            sc.Equal(0, World.FrameOrder.Count, "no frame forwarding");
        }

        private static void SwitchValues(Sc sc)
        {
            var values = new (string Name, string Value, string Reason)[]
            {
                ("TC_CORPSE_ROTATION_DISABLE", "0", "a module"), ("COOP_PACK_DEAD_CAMERA_DISABLE", "true", "a module"), ("TC_DIAG_DISABLE", "TRUE", "a module"),
                ("TC_DIALOG_PRESENCE_DISABLE", "yes", "a module"), ("TC_DOWNED_ANCHOR_DISABLE", "on", "a module"), ("TC_FLINT_DISABLE", " 1", "a module"),
                ("TC_FRAME_DISABLE", "1 ", "a module"), ("TC_INVENTORY_DISABLE", "01", "a module"), ("TC_LOAD_DISABLE", "+1", "a module"),
                ("TC_LOBBY_DISABLE", "1.0", "a module"), ("TC_MOB_REGISTRATION_DISABLE", "2", "a module"), ("TC_NETWORK_DISABLE", "-1", "a module"),
                ("TC_MODULES_DISABLE", "true", "all modules"), ("COOP_PACK_DISABLE", "0", "all modules"), ("TC_PATCH_COUNTERS_DISABLE", "yes", "the patch counters"),
            };
            foreach (var v in values)
                sc.Env[v.Name] = v.Value;
            sc.Env["TC_QA_MODULE_FAIL_AFTER"] = "coopsyncfixes";
            sc.Install();
            ExpectTerminals(sc, Defaults());
            ExpectSummary(sc, Sum());
            var notes = Notes(sc);
            sc.Equal(values.Length + 1, notes.Count, "one note per value: " + string.Join(" | ", notes));
            foreach (var v in values)
                sc.Equal(1, notes.Count(l => l == v.Name + "=" + v.Value + " ignored: only the value 1 switches " + (v.Reason == "a module" ? "a module" : v.Reason) + " off"), "note for " + v.Name);
            sc.Equal(1, notes.Count(l => l == "TC_QA_MODULE_FAIL_AFTER=coopsyncfixes ignored: COOP_PROBE is not 1 (QA switches act only in QA runs)"), "QA without COOP_PROBE");
            sc.True(!PatchCounters.Disabled, "counters on (only 1 switches them off)");
        }

        private static void NotesRetired(Sc sc)
        {
            sc.Env["COOP_PACK_SHARED_PROXY_DISABLE"] = "1";
            sc.Env["COOP_QA_OPT_T3_SYMBOLIC"] = "yes";
            sc.Env["COOP_LOBBY_VERSION_DISABLE"] = "1";
            sc.Install();
            ExpectTerminals(sc, Defaults());
            var n = Notes(sc);
            sc.Seq(new[] { "COOP_PACK_SHARED_PROXY_DISABLE=1 ignored (retired)", "COOP_QA_OPT_T3_SYMBOLIC=yes ignored (retired)", "COOP_LOBBY_VERSION_DISABLE=1 accepted: VERSION removed (D-M1-13)" }, n, "retired and VERSION notes");
        }

        private static void NotesQa(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_MODULE_FAIL_AFTER"] = "NoSuchPart";
            sc.Env["TC_QA_FAULT"] = "bogus";
            sc.Env["TC_QA_STALL"] = "bad:5";
            sc.Install();
            ExpectTerminals(sc, Defaults());
            sc.Seq(new[]
            {
                "TC_QA_MODULE_FAIL_AFTER=NoSuchPart ignored: no module part has this name",
                "TC_QA_FAULT=bogus ignored: expected <Part>@frame, <Part>@gameinit or <Part>@gate:<gate> with a module part name",
                "TC_QA_STALL=bad:5 ignored: expected <step>:<ms> with a breadcrumb step of LastStep and 1..300000 ms",
            }, Notes(sc), "QA notes");
        }

        private static void NotesQaAlias(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_MODULE_FAIL_AFTER"] = "CoopDiag";
            sc.Env["COOP_QA_PACK_FAIL_AFTER"] = "CoopFlintFix";
            sc.Install();
            sc.Seq(new[] { "COOP_QA_PACK_FAIL_AFTER=CoopFlintFix ignored: TC_QA_MODULE_FAIL_AFTER=CoopDiag takes precedence", "QA armed: TC_QA_MODULE_FAIL_AFTER=CoopDiag" }, Notes(sc), "precedence notes");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [3] = Failed(3, "QA fault injection \\(TC_QA_MODULE_FAIL_AFTER\\)", "rollback complete \\(1/1 steps\\)") }));
        }

        // ------------------------------------------------------------ failures (Alpha2: fail-*)
        private static void FailInitFirst(Sc sc)
        {
            World.PlanFor(1).AfterInit = e => throw new InvalidOperationException("stub init failed (row 1)");
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [1] = Failed(1, "stub init failed \\(row 1\\)", "rollback complete \\(1/1 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { 1 }));
            sc.True(!Patched(Targets.Of(1)), "row 1's patch rolled back");
            sc.Seq(new[] { 1 }, World.AfterRollbackOrder, "AfterRollback once");
            sc.Equal(ModuleState.Failed, State(1), "state Failed");
            sc.True(!Present(1), "not present");
            sc.True(!PatchCounters.IsInstalled(1, PatchCounters.Single), "counter mark cleared by the rollback");
            sc.True(Patched(Targets.Of(2), World.OwnerOf(2)), "the next module installed");
        }

        private static void FailCreate(Sc sc, int row, Func<ModuleContext, ModuleInstance> create, string message)
        {
            World.PlanFor(row).Create = create;
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [row] = Failed(row, Regex.Escape(message), "rollback complete \\(0/0 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { row }));
            sc.Equal(ModuleState.Failed, State(row), "state Failed");
            sc.Equal(ModuleTable.Count - 1, World.CreateOrder.Count, "the other modules are created");
        }

        private static void FailUnwrap(Sc sc)
        {
            World.PlanFor(1).BeforeInit = e => throw new TargetInvocationException(new InvalidOperationException("inner of row 1"));
            World.PlanFor(2).BeforeInit = e => throw new InvalidOperationException("outer of row 2", new FormatException("inner of row 2"));
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string>
            {
                [1] = Failed(1, "inner of row 1", "rollback complete \\(0/0 steps\\)"),
                [2] = Failed(2, "outer of row 2", "rollback complete \\(0/0 steps\\)"),
            }));
        }

        private static void FailDeferredPart(Sc sc)
        {
            World.PlanFor(16).AfterInit = e => throw new InvalidOperationException("stub deferred part failed");
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [16] = Failed(16, "stub deferred part failed", "rollback complete \\(1/1 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { 16 }));
            ModuleHost.GameInit();
            sc.One(sc.Modules(), "^game init: deferred=0$", "nothing deferred");
            sc.Equal(0, World.GameInitOrder.Count, "no OnGameInit");
        }

        private static void FailFramePart(Sc sc)
        {
            World.PlanFor(18).AfterInit = e => throw new InvalidOperationException("stub frame part failed");
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [18] = Failed(18, "stub frame part failed", "rollback complete \\(1/1 steps\\)") }));
            ModuleHost.Frame(0.1);
            sc.Seq(FrameRows.Where(n => n != 18), World.FrameOrder, "a failed frame module is not forwarded");
        }

        private static void FailCsf(Sc sc)
        {
            var p = World.PlanFor(19);
            p.NoDefaultPatch = true;
            p.AfterInit = e =>
            {
                foreach (var x in new[] { "X1", "X2", "X3" })
                    HookHub.Patch(ModuleId.SyncFixes, e.Harmony, Targets.Named(x), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
                throw new InvalidOperationException("stub CSF failed after 3 patches");
            };
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Failed(19, "stub CSF failed after 3 patches", "rollback complete \\(3/3 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { 19 }));
            foreach (var x in new[] { "X1", "X2", "X3" })
                sc.True(!Patched(Targets.Named(x)), x + " rolled back (0 patches of its owner)");
            sc.Seq(new[] { 19 }, World.AfterRollbackOrder, "IRollbackAware.AfterRollback once (CSF's RepairInitializationComplete reset)");
            var rolled = HookHub.InstallLines().Where(l => l.StartsWith("19\t", StringComparison.Ordinal)).ToList();
            sc.True(rolled.Count == 3 && rolled.All(l => l.Split('\t')[7] == "rolledBack"), "install list: 3 records rolledBack");
            ModuleHost.Frame(0.1);
            sc.Seq(FrameRows.Where(n => n != 19), World.FrameOrder, "the failed frame module is not forwarded");
        }

        private static void FailCsfRollbackIncomplete(Sc sc)
        {
            var p = World.PlanFor(19);
            p.NoDefaultPatch = true;
            p.AfterInit = e =>
            {
                HookHub.Patch(ModuleId.SyncFixes, e.Harmony, Targets.Named("X1"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
                HookHub.AddEvent(ModuleId.SyncFixes, Events.StickyEvent, (Action)Handlers.OnSticky);
                HookHub.Patch(ModuleId.SyncFixes, e.Harmony, Targets.Named("X2"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
                throw new InvalidOperationException("stub CSF failed");
            };
            sc.Install();
            string step = "native event:TwinCells\\.Tests\\.Parts\\.G10\\.Events::Sticky TwinCells\\.Tests\\.Parts\\.G10\\.Handlers::OnSticky";
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Failed(19, "stub CSF failed", "rollback incomplete \\(2/3 steps; first failed: " + step + "\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { 19 }, incomplete: true));
            sc.One(sc.Hub(), "^CoopSyncFixes rollback step failed: " + step + ": remove refused by the stand-in$", "the failed step line");
            sc.True(!Patched(Targets.Named("X1")) && !Patched(Targets.Named("X2")), "the other two steps undone");
            // M1 B3 fixes round 1: AfterRollback runs after an incomplete rollback too (CSF's RepairInitializationComplete reset)
            sc.Seq(new[] { 19 }, World.AfterRollbackOrder, "IRollbackAware.AfterRollback once, also when the rollback is incomplete");
        }

        // ------------------------------------------------------------ QA fail-after (Alpha2: fault-csf, fault-other)
        private static void FaultCsf(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_MODULE_FAIL_AFTER"] = "CoopSyncFixes";
            // M1 B10a (the new fault-csf stub, migration design B10 row): row 16's stub now does what the real part 16 does at game init
            // (ShrineLateDeathPatch.cs:103, Companion's text :87): CSF not present -> "Exact companion required: CoopSyncFixes", so
            // only CSF and 16 fail and part 17 stays installed (port review 10.6; native row fault-csf, PackChecks.ps1:286).
            // Before B10a the stub logged "companion CoopSyncFixes absent" and installed at game init.
            World.PlanFor(16).GameInit = e =>
            {
                if (!ModuleHost.Present(ModuleId.SyncFixes))
                {
                    e.Ctx.Log("companion CoopSyncFixes absent");
                    throw new InvalidOperationException("Exact companion required: CoopSyncFixes");
                }
            };
            sc.Install();
            sc.Seq(new[] { "QA armed: TC_QA_MODULE_FAIL_AFTER=CoopSyncFixes" }, Notes(sc), "QA note");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Failed(19, "QA fault injection \\(TC_QA_MODULE_FAIL_AFTER\\)", "rollback complete \\(1/1 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { 19 }));
            sc.True(!Patched(Targets.Of(19)), "CSF's patch rolled back");
            var keys = PatchCounters.InstalledKeys();
            sc.Equal(ModuleTable.Count - 1, keys.Count, "all other counter keys are installed");
            sc.True(!keys.Any(k => k.StartsWith("CoopSyncFixes/", StringComparison.Ordinal)), "0 installed patches for CSF's owner");
            ModuleHost.GameInit();
            sc.One(sc.Modules(), "^CoopShrineDeathFix: companion CoopSyncFixes absent$", "ShrineDeath sees CSF absent through ModuleHost (companion-typed)");
            sc.One(sc.Modules(), "^CoopShrineDeathFix failed at game init: Exact companion required: CoopSyncFixes; rollback complete \\((\\d+)/\\1 steps\\)$", "ShrineDeath fails at game init with the real part 16's companion text (M1 B10a)");
            sc.None(sc.Modules(), "^CoopShrineDeathFix installed at game init", "ShrineDeath does not install at game init");
            sc.Equal(ModuleState.Failed, State(16), "row 16 Failed");
            sc.Equal(ModuleState.Installed, State(17), "part 17 stays installed after CSF fails (only CSF and 16 fail)");
            sc.True(Patched(Targets.Of(17), World.OwnerOf(17)), "row 17 keeps its patch");
            sc.True(!Patched(Targets.Of(16)) && !Patched(Targets.Named("G16")), "row 16 left no patch");
        }

        private static void FaultAfter(Sc sc, string name, int row)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env[name] = Part(row);
            var rows = Enumerable.Range(1, ModuleTable.Count);
            sc.Install();
            bool alias = name == SwitchTable.QaFailAfterAlias;
            sc.Seq(new[] { "QA armed: " + name + "=" + Part(row) + (alias ? " (alias of TC_QA_MODULE_FAIL_AFTER)" : "") }, Notes(sc), "QA note");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [row] = Failed(row, "QA fault injection \\(" + name + "\\)", "rollback complete \\(1/1 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { row }));
            sc.True(!Patched(Targets.Of(row)), "rolled back: 0 patches of its owner");
            sc.True(!PatchCounters.IsInstalled(row, PatchCounters.Single), "its counter mark cleared");
            sc.Seq(new[] { row }, World.AfterRollbackOrder, "AfterRollback once");
            sc.True(rows.Where(k => k != row).All(k => Patched(Targets.Of(k), World.OwnerOf(k))), "every other module keeps its patch");
        }

        private static void FaultNoProbe(Sc sc)
        {
            sc.Env["TC_QA_MODULE_FAIL_AFTER"] = "CoopSyncFixes";
            sc.Install();
            sc.Seq(new[] { "TC_QA_MODULE_FAIL_AFTER=CoopSyncFixes ignored: COOP_PROBE is not 1 (QA switches act only in QA runs)" }, Notes(sc), "ignored without COOP_PROBE");
            ExpectTerminals(sc, Defaults());
        }

        // ------------------------------------------------------------ frame forwarding gate (Alpha2: gate-*, frame-state)
        private static void GateConsecutive(Sc sc)
        {
            World.PlanFor(21).Frame = (e, k) => throw new InvalidOperationException("stub frame fault " + k);
            sc.Install();
            for (int i = 0; i < 10; i++)
                ModuleHost.Frame(0.016);
            var m = sc.Modules();
            sc.One(m, "^CoopBossOutroFix frame fault: stub frame fault 1$", "the first-fault line");
            sc.One(m, "^CoopBossOutroFix frame switched off for this session after 8 faults$", "the trip line after 8 consecutive faults");
            sc.Equal(1, m.Count(l => l.StartsWith("CoopBossOutroFix frame ", StringComparison.Ordinal) && l.Contains(" fault: ")), "one fault line only");
            sc.Equal(8, World.Entries[21]!.FrameCalls, "tripped after 8 frames");
            foreach (var n in new[] { 18, 19, 22 })
            {
                sc.Equal(10, World.Entries[n]!.FrameCalls, "row " + n + " keeps running");
                sc.Equal(10L, PatchCounters.Read(n), "row " + n + " counter advances (its target runs every frame)");
            }
        }

        private static void GateTotal(Sc sc)
        {
            World.PlanFor(22).Frame = (e, k) => { if (k % 2 == 1) throw new InvalidOperationException("stub frame fault " + k); };
            sc.Install();
            for (int i = 0; i < 130; i++)
                ModuleHost.Frame(0.016);
            var m = sc.Modules();
            sc.One(m, "^CoopBossTargetFix frame fault: stub frame fault 1$", "the first-fault line");
            sc.One(m, "^CoopBossTargetFix frame switched off for this session after 64 faults$", "the trip line at 64 total faults (consecutive never 8)");
            sc.Equal(127, World.Entries[22]!.FrameCalls, "tripped at the 127th frame (64th fault)");
            sc.Equal(130, World.Entries[21]!.FrameCalls, "row 21 keeps running");
        }

        private static void GameInitThrow(Sc sc)
        {
            World.PlanFor(16).GameInit = e => throw new InvalidOperationException("stub game init failed");
            sc.Install();
            ModuleHost.GameInit();
            sc.One(sc.Modules(), "^CoopShrineDeathFix failed at game init: stub game init failed; rollback complete \\(2/2 steps\\)$", "game-init failure with the module's whole rollback");
            sc.Equal(ModuleState.Failed, State(16), "state Failed");
            sc.True(!Patched(Targets.Of(16)) && !Patched(Targets.Named("G16")), "both installs of row 16 rolled back");
            sc.Seq(new[] { 16 }, World.AfterRollbackOrder, "AfterRollback once");
        }

        private static void FrameState(Sc sc)
        {
            ModuleHost.Frame(1.0);
            sc.Equal(0, World.FrameOrder.Count, "Frame before Install is a no-op");
            sc.Env["TC_BOSS_TARGET_DISABLE"] = "1";
            World.PlanFor(18).AfterInit = e => throw new InvalidOperationException("stub frame part failed");
            sc.Install();
            ModuleHost.Frame(0.25);
            sc.Seq(FrameRows.Where(n => n != 18 && n != 22), World.FrameOrder, "only installed frame modules are forwarded");
            sc.Equal(0.25, World.Entries[19]!.LastDt, "dt passed through");
        }

        // ------------------------------------------------------------ QA faults (D-M1-10; gap G2-B3-2)
        private static void QaFrame(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = "CoopBossOutroFix@frame";
            sc.Install();
            sc.Seq(new[] { "QA armed: TC_QA_FAULT=CoopBossOutroFix@frame" }, Notes(sc), "QA note");
            for (int i = 0; i < 10; i++)
                ModuleHost.Frame(0.016);
            var m = sc.Modules();
            sc.One(m, "^CoopBossOutroFix frame fault: QA fault injection \\(TC_QA_FAULT=CoopBossOutroFix@frame\\)$", "first fault");
            sc.One(m, "^CoopBossOutroFix frame switched off for this session after 8 faults$", "switched off after 8");
            sc.Equal(0, World.Entries[21]!.FrameCalls, "the forwarder throws before the module");
            foreach (var n in new[] { 18, 19, 22 })
                sc.Equal(10, World.Entries[n]!.FrameCalls, "row " + n + " keeps running");
        }

        private static void QaRefused(Sc sc, string value, string reason)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = value;
            sc.Install();
            sc.Seq(new[] { "TC_QA_FAULT=" + value + " ignored: " + reason }, Notes(sc), "refused for a module without that event");
            for (int i = 0; i < 9; i++)
                ModuleHost.Frame(0.016);
            ModuleHost.GameInit();
            foreach (var n in FrameRows)
                sc.Equal(9, World.Entries[n]!.FrameCalls, "row " + n + " forwarded every frame");
            sc.None(sc.Modules(), " fault: | failed at game init: ", "no fault and no game-init failure");
        }

        private static void QaGameInit(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = "CoopShrineDeathFix@gameinit";
            sc.Install();
            sc.Seq(new[] { "QA armed: TC_QA_FAULT=CoopShrineDeathFix@gameinit" }, Notes(sc), "QA note");
            ModuleHost.GameInit();
            sc.One(sc.Modules(), "^CoopShrineDeathFix failed at game init: QA fault injection \\(TC_QA_FAULT=CoopShrineDeathFix@gameinit\\); rollback complete \\(1/1 steps\\)$", "game-init QA fault");
            sc.Equal(0, World.GameInitOrder.Count, "OnGameInit not reached");
        }

        private static void QaGatePart(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = "CoopPadFix@gate:load";
            World.PlanFor(27).BeforeInit = e => e.Gate = new FaultGate("load", FaultPolicies.Standard);
            World.PlanFor(9).BeforeInit = e => e.Gate = new FaultGate("load", FaultPolicies.Standard);
            var outside = new FaultGate("load", FaultPolicies.Standard);
            sc.Install();
            sc.Seq(new[] { "QA armed: TC_QA_FAULT=CoopPadFix@gate:load" }, Notes(sc), "QA note");
            var pad = World.Entries[27]!.Gate!;
            var load = World.Entries[9]!.Gate!;
            sc.Equal(27, pad.Module, "the pad gate belongs to row 27 (constructed in its Initialize)");
            sc.Equal(9, load.Module, "the load part's gate belongs to row 9");
            sc.Equal(0, outside.Module, "a gate made outside every module call belongs to none");
            bool padThrew = false, loadThrew = false, outsideThrew = false;
            try { pad.Ok(); } catch (InvalidOperationException) { padThrew = true; }
            try { load.Ok(); } catch (InvalidOperationException) { loadThrew = true; }
            try { outside.Ok(); } catch (InvalidOperationException) { outsideThrew = true; }
            sc.True(padThrew, "the named part's gate throws");
            sc.True(!loadThrew, "another part's gate with the same owner does not (gap G2-B3-2)");
            sc.True(!outsideThrew, "a gate of no module does not");
            for (int i = 0; i < 8; i++)
            {
                try { pad.Ok(); } catch { pad.Fail(); }
            }

            sc.True(pad.Tripped, "the part's own catch -> Fail path trips it (Standard 8)");
        }

        private static void QaGateModule(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = "CoopBossOutroFix@gate:CoopBossOutroFix";
            sc.Install();
            for (int i = 0; i < 10; i++)
                ModuleHost.Frame(0.016);
            var m = sc.Modules();
            sc.One(m, "^CoopBossOutroFix frame fault: QA fault injection: TC_QA_FAULT gate CoopBossOutroFix$", "the module gate's Ok throws");
            sc.One(m, "^CoopBossOutroFix frame switched off for this session after 8 faults$", "the module gate trips");
            sc.Equal(8, World.Entries[21]!.FrameCalls, "the module ran until its gate tripped");
            sc.Equal(10, World.Entries[22]!.FrameCalls, "another frame module is not affected");
        }

        private static void QaStall(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_STALL"] = "p2.select.enter:5";
            World.PlanFor(2).AfterInit = e =>
            {
                LastStep.Enter("p2.select.enter");
                LastStep.Exit("p2.select.enter");
                LastStep.Enter("p2.select.enter");
            };
            sc.Install();
            var m = sc.Modules();
            sc.Seq(new[] { "QA armed: TC_QA_STALL=p2.select.enter:5 (sleeps once, at the first mark of that step)" }, Notes(sc), "QA note");
            sc.One(m, "^QA stall at p2\\.select\\.enter: sleeping 5 ms \\(TC_QA_STALL\\)$", "the stall line, once");
            sc.One(m, "^QA stall at p2\\.select\\.enter ended$", "the end line, once");
        }

        // ------------------------------------------------------------ cross-module state (Alpha2: R1-R15 through ModuleHost)
        private static void PresentEarlier(Sc sc)
        {
            sc.Env["TC_OPT_DISABLE"] = "1";
            World.PlanFor(2).AfterInit = e => throw new InvalidOperationException("stub row 2 failed");
            World.PlanFor(7).BeforeInit = e =>
            {
                World.Bag["19"] = ModuleHost.Present(ModuleId.SyncFixes);
                World.Bag["20"] = ModuleHost.Present(ModuleId.Opt);
                World.Bag["2"] = ModuleHost.Present(ModuleId.DeadCamera);
                World.Bag["self"] = ModuleHost.StateOf(ModuleId.Frame);
            };
            sc.Install();
            sc.Equal(true, World.Bag["19"], "a later module that is on is present (Pending) for an earlier one");
            sc.Equal(false, World.Bag["20"], "a later module that is off is absent already (pre-pass)");
            sc.Equal(false, World.Bag["2"], "an earlier module that failed is absent");
            sc.Equal(ModuleState.Pending, World.Bag["self"], "a module is Pending during its own Initialize");
            sc.True(Present(19) && !Present(20) && !Present(2), "after install");
        }

        private static void TypeLoadCreate(Sc sc)
        {
            World.PlanFor(5).Create = SpecialCreates.Absent;
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [5] = Failed(5, "Could not load file or assembly 'TwinCells\\.G10\\.Absent[^']*'.*", "rollback complete \\(0/0 steps\\)") }));
            ExpectSummary(sc, Sum(failed: new[] { 5 }));
            sc.Equal(ModuleTable.Count - 1, World.CreateOrder.Count, "JIT isolation: every other module created");
        }

        private static void ShapeMismatch(Sc sc)
        {
            World.PlanFor(21).Create = ctx => { var e = new StubEntry(ctx); return new ModuleInstance(e, e.Initialize); };
            World.PlanFor(3).Create = ctx => { var e = new StubEntry(ctx); return new ModuleInstance(e, e.Initialize, frame: e.OnFrameUpdate); };
            World.PlanFor(16).Create = ctx => { var e = new StubEntry(ctx); return new ModuleInstance(e, e.Initialize); };
            World.PlanFor(4).Create = ctx => { var e = new StubEntry(ctx); return new ModuleInstance(e, e.Initialize, gameInit: e.OnGameInit); };
            sc.Install();
            const string none = "rollback complete \\(0/0 steps\\)";
            ExpectTerminals(sc, Defaults(new Dictionary<int, string>
            {
                [3] = Failed(3, "OnFrameUpdate given for a module without frame forwarding", none),
                [4] = Failed(4, "OnGameInit given for a module without a game-init event", none),
                [16] = Failed(16, "a game-init module without OnGameInit", none),
                [21] = Failed(21, "a frame module without OnFrameUpdate", none),
            }));
        }

        private static void AfterRollbackThrows(Sc sc)
        {
            var p = World.PlanFor(19);
            p.AfterInit = e => throw new InvalidOperationException("stub CSF failed");
            p.AfterRollback = e => throw new InvalidOperationException("stub AfterRollback failed");
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Failed(19, "stub CSF failed", "rollback complete \\(1/1 steps\\); AfterRollback failed: stub AfterRollback failed") }));
            ExpectSummary(sc, Sum(failed: new[] { 19 }, incomplete: true));
        }

        // ------------------------------------------------------------ transpilers (D-M1-22; G-PATCH runtime half offline)
        private static TranspilerRow TRow(int slot, int module, string transpiler, string target, int expected)
        {
            var line = slot + "\t" + ModuleTable.Row((ModuleId)module).Folder + "\t" + HookHub.MethodKey(typeof(Transpilers).GetMethod(transpiler)!) + "\t" +
                       HookHub.TargetKey(Targets.Named(target)) + "\t" + expected + "\treported\t-";
            if (!TranspilerRow.TryParse(line, out var row, out var error))
                throw new InvalidOperationException("transpiler row: " + error);
            return row!;
        }

        private static void PatchTr(StubEntry e, string transpiler, int priority = -1) =>
            HookHub.Patch(e.Ctx.Id, e.Harmony, Targets.Named("Tr"), transpiler: HookHub.Transpiler(typeof(Transpilers), transpiler, priority));

        private static string TrKey => K(Targets.Named("Tr"));

        private static void TranspilerCountOk(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "A", "Tr", 2) };
            var p = World.PlanFor(8);
            p.NoDefaultPatch = true;
            p.AfterInit = e => PatchTr(e, "A");
            sc.Install();
            sc.One(sc.Hub(), "^CoopInventoryFix transpiler 1 on " + TrKey + ": sites=2/2 ok$", "the decision line");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [8] = Installed(8, 1, 1) }));
            ExpectSummary(sc, Sum(transpilers: 1));
            sc.Equal(14, Call(Targets.Named("Tr"), 1), "the transpiled target still computes");
        }

        private static void TranspilerCountMismatch(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "A", "Tr", 5) };
            var p = World.PlanFor(8);
            p.NoDefaultPatch = true;
            p.AfterInit = e => PatchTr(e, "A");
            sc.Install();
            sc.One(sc.Hub(), "^CoopInventoryFix transpiler 1 on " + TrKey + ": sites=2/5 MISMATCH$", "the MISMATCH line");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [8] = Failed(8, "CoopInventoryFix: transpiler 1 on " + TrKey + ": sites=2/5 MISMATCH", "rollback complete \\(1/1 steps\\)") }));
            sc.True(!Patched(Targets.Named("Tr")), "failed closed and rolled back");
        }

        private static void TranspilerCountMissing(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "N", "Tr", 2) };
            var p = World.PlanFor(8);
            p.NoDefaultPatch = true;
            p.AfterInit = e => PatchTr(e, "N");
            sc.Install();
            sc.One(sc.Hub(), "^CoopInventoryFix transpiler 1 on " + TrKey + ": sites=none/2 MISMATCH$", "the no-report line");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [8] = Failed(8, "CoopInventoryFix: transpiler 1 on " + TrKey + " did not report its count in its install", "rollback complete \\(1/1 steps\\)") }));
            sc.True(!Patched(Targets.Named("Tr")), "rolled back");
        }

        private static void TranspilerNoRow(Sc sc)
        {
            var p = World.PlanFor(8);
            p.NoDefaultPatch = true;
            p.AfterInit = e => PatchTr(e, "C");
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string>
            {
                [8] = Failed(8, "CoopInventoryFix: transpiler " + MK(typeof(Transpilers), "C") + " on " + TrKey + " has no reported row in build/transpilers\\.tsv", "rollback complete \\(0/0 steps\\)"),
            }));
            sc.True(!Patched(Targets.Named("Tr")), "nothing installed");
        }

        private static void TranspilerRerunForeign(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "A", "Tr", 2), TRow(2, 10, "B", "Tr", 1) };
            var a = World.PlanFor(8);
            a.NoDefaultPatch = true;
            a.AfterInit = e => PatchTr(e, "A");
            var b = World.PlanFor(10);
            b.NoDefaultPatch = true;
            b.AfterInit = e => PatchTr(e, "B", Priority.First);
            sc.Install();
            var hub = sc.Hub();
            sc.One(hub, "^CoopInventoryFix transpiler 1 on " + TrKey + ": sites=2/2 ok$", "A decided in its own install");
            sc.One(hub, "^CoopLobby transpiler 2 on " + TrKey + ": sites=1/1 ok$", "B decided in its own install");
            sc.One(hub, "^CoopInventoryFix transpiler 1 on " + TrKey + ": rerun sites=3/2$", "A re-run by B's Patch on B's output: logged only");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [8] = Installed(8, 1, 1), [10] = Installed(10, 1, 1) }));
            ExpectSummary(sc, Sum(transpilers: 2, rerun: 1));
            sc.Equal(1, HookHub.RerunMismatch, "rerunMismatch=1");
        }

        private static void TranspilerRerunRollback(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "A", "Tr", 2), TRow(2, 10, "B", "Tr", 1) };
            var a = World.PlanFor(8);
            a.NoDefaultPatch = true;
            a.AfterInit = e => PatchTr(e, "A");
            var b = World.PlanFor(10);
            b.NoDefaultPatch = true;
            b.AfterInit = e =>
            {
                PatchTr(e, "B", Priority.First);
                throw new InvalidOperationException("stub Lobby failed after its transpiler");
            };
            sc.Install();
            sc.One(sc.Hub(), "^CoopInventoryFix transpiler 1 on " + TrKey + ": rerun sites=2/2$", "B's rollback re-runs A: logged, no decision, no re-entry");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string>
            {
                [8] = Installed(8, 1, 1),
                [10] = Failed(10, "stub Lobby failed after its transpiler", "rollback complete \\(1/1 steps\\)"),
            }));
            ExpectSummary(sc, Sum(failed: new[] { 10 }, transpilers: 1, rerun: 1));
            sc.Equal(ModuleState.Installed, State(8), "A stays installed");
            sc.True(Patched(Targets.Named("Tr"), World.OwnerOf(8)) && !Patched(Targets.Named("Tr"), World.OwnerOf(10)), "only A's transpiler is left");
        }

        private static void TranspilerGameInitAfterCommit(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "A", "Tr", 2), TRow(3, 16, "C", "Tr", 1) };
            var a = World.PlanFor(8);
            a.NoDefaultPatch = true;
            a.AfterInit = e => PatchTr(e, "A");
            World.PlanFor(16).GameInit = e => PatchTr(e, "C");
            sc.Install();
            ModuleHost.GameInit();
            var hub = sc.Hub();
            sc.One(hub, "^CoopShrineDeathFix transpiler 3 on " + TrKey + ": sites=1/1 ok$", "the game-init transpiler decided in its game-init transaction");
            sc.None(hub, " rerun ", "A's re-run gave the same count: no line");
            sc.One(sc.Modules(), "^CoopShrineDeathFix installed at game init in \\d+ ms: harmony=3 transpilers=1 hooks=0 adopted=0$", "game-init install with the transpiler");
            sc.Equal(ModuleState.Installed, State(8), "the committed transpiler's module stays installed");
            sc.Equal(0, HookHub.RerunMismatch, "rerunMismatch=0");
        }

        // M1 B7a (gap G3-P-4): one transpiler method installed on two targets with a build/transpilers.tsv row per target (part
        // 23's DownedLevelTestTranspiler on ApplyRemoteDownedGhostPositions and FindNearestReviveTarget; the parts pass writes its
        // report as Matched(first slot, n, __originalMethod)). Each install decides its own slot (Tr: 2 sites, slot 1; Tr2: 3
        // sites, slot 3); another module's Patch of Tr2 (the stand-in B, which reports its slot 2) re-runs D on Tr2 only, and
        // that re-run is judged against slot 3 (rerun sites=4/3), never slot 1; a report with a method that no row of D names is
        // logged and counts nowhere.
        private static void TranspilerPerTarget(Sc sc)
        {
            var tr = Targets.Named("Tr");
            var tr2 = Targets.Named("Tr2");
            sc.Overrides.Transpilers = new[] { TRow(1, 8, "D", "Tr", 2), TRow(3, 8, "D", "Tr2", 3), TRow(2, 10, "B", "Tr2", 1) };
            var a = World.PlanFor(8);
            a.NoDefaultPatch = true;
            a.AfterInit = e =>
            {
                HookHub.Patch(e.Ctx.Id, e.Harmony, tr, transpiler: HookHub.Transpiler(typeof(Transpilers), nameof(Transpilers.D)));
                HookHub.Patch(e.Ctx.Id, e.Harmony, tr2, transpiler: HookHub.Transpiler(typeof(Transpilers), nameof(Transpilers.D)));
            };
            var b = World.PlanFor(10);
            b.NoDefaultPatch = true;
            b.AfterInit = e => HookHub.Patch(e.Ctx.Id, e.Harmony, tr2, transpiler: HookHub.Transpiler(typeof(Transpilers), nameof(Transpilers.B), Priority.First));
            sc.Install();
            var hub = sc.Hub();
            sc.One(hub, "^CoopInventoryFix transpiler 1 on " + K(tr) + ": sites=2/2 ok$", "the install on Tr decides slot 1");
            sc.One(hub, "^CoopInventoryFix transpiler 3 on " + K(tr2) + ": sites=3/3 ok$", "the install on Tr2 decides slot 3");
            sc.One(hub, "^CoopLobby transpiler 2 on " + K(tr2) + ": sites=1/1 ok$", "B decided in its own install");
            sc.One(hub, "^CoopInventoryFix transpiler 3 on " + K(tr2) + ": rerun sites=4/3$", "B's Patch re-runs D on Tr2: judged against slot 3");
            sc.None(hub, "^CoopInventoryFix transpiler 1 on " + K(tr2), "no report of slot 1 on Tr2");
            sc.None(hub, " MISMATCH$", "no decision failed");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [8] = Installed(8, 2, 2), [10] = Installed(10, 1, 1) }));
            ExpectSummary(sc, Sum(harmonyDelta: 1, transpilers: 3, rerun: 1));
            sc.Equal(1, HookHub.RerunMismatch, "rerunMismatch=1 (the re-run on Tr2 against slot 3)");
            sc.Equal(14, Call(tr, 1), "Tr still computes");
            sc.Equal(13, Call(tr2, 1), "Tr2 still computes");
            var other = Targets.Named("Direct");
            Transpilers.D(new List<CodeInstruction>(), other);
            sc.One(sc.Hub(), "^transpiler report for unknown slot 1 on " + K(other) + ": sites=0 \\(ignored\\)$", "a method that no row of D names: logged, counted nowhere");
            sc.Equal(1, HookHub.RerunMismatch, "the unknown report changes no slot");
        }

        // M1 B10a (spike S-IF4, migration design section 3 row G-PATCH as revised by T10): the chained transpiler dry run, offline,
        // in the G10 child (TwinCells.dll with the pinned GameProxy loaded). Offline, the real install never reaches these
        // transpilers (part 19 fails at its first native subscription before them, part 16 at game init before its own), so the
        // dry run takes the counts: all transpilers of one target run chained, in Harmony order (PatchProcessor's own sort of
        // the two patches, part 16 registered first so that only its after= can put CSF first), on that target's original
        // instructions (PatchProcessor.GetOriginalInstructions; nothing is patched). On MobsSynchronization::Hook_Mob_onDie
        // CSF's EliteObserveOriginalDeathCallsite (slot 10, 1) runs, then part 16's ReplaceNativeCall (slot 7, 1) on CSF's
        // output; CSF's other two transpilers run alone on their targets (slot 9, 2; slot 11, 1). Each count is asserted twice:
        // as the report the transpiler makes (HookHub.Matched(slot, sites) as the parts pass rewrote it; HookHub has no slot
        // rows in this scenario, so the report is logged as unknown and counts nowhere) and as the helper calls in the output
        // (the helpers column of build/transpilers.tsv).
        // M1 B11b (gap G10-B11-2 of offline verification): no count, owner or order is a literal any more. Each expected count
        // is the TwinCells.Transpilers.tsv row the DLL embeds (slots 7-11, each row checked to name the transpiler and target the
        // dry run runs); the two Patch objects take CoopSyncFixes' transpiler owner and part 16's owner, priority, before and after
        // from build/patch-targets.txt, accepted only when its data rows are this build's (Harness.BuildPatchTargets: build.json
        // partsPass.patchTargetsSha256), and part 16's after must be CSF's owner there.
        private static void TranspilerChainCsf(Sc sc)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            // HookHub's sink: the stub world's install of row 1 alone, with no transpiler rows (the reports below find no slot)
            sc.Overrides.Transpilers = Array.Empty<TranspilerRow>();
            sc.Install(1);
            var asm = typeof(global::CoopSyncFixes).Assembly;
            MethodInfo M(Type t, string name)
            {
                var ms = t.GetMethods(F).Where(x => x.Name == name).ToList();
                if (ms.Count != 1)
                    throw new InvalidOperationException(t.FullName + "::" + name + ": " + ms.Count + " methods of that name");
                return ms[0];
            }
            List<CodeInstruction> Run(MethodInfo transpiler, List<CodeInstruction> input)
            {
                try { return ((IEnumerable<CodeInstruction>)transpiler.Invoke(null, new object[] { input })!).ToList(); }
                catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
            }
            var csf = typeof(global::CoopSyncFixes);
            var p16 = typeof(global::ShrineLateDeathPatch);
            var onDie = M(asm.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!, "Hook_Mob_onDie");
            var doors = M(asm.GetType("DeadCellsMultiplayerMod.Interaction.InteractionSync", true)!, "ApplyRemoteDoorEvents");
            var weapon = M(asm.GetType("DeadCellsMultiplayerMod.ModEntry", true)!, "ApplyRemoteWeaponUpdate");
            var observe = M(csf, "EliteObserveOriginalDeathCallsite");
            var replace = M(p16, "ReplaceNativeCall");
            var invokeOriginal = M(csf, "EliteInvokeOriginalDeath");
            var dispatch = M(p16, "DispatchNativeOriginal");
            var nativeOrig = (MethodInfo)csf.GetField("EliteNativeOrigOnDie", F)!.GetValue(null)!;
            // M1 B11b: the expected counts of slots 7-11 from the embedded table, each row naming the transpiler and target used here
            var table = (ReadDllResource(ModuleHost.TranspilersResource) ?? new List<string>()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
                                                                                       .Select(l => l.TrimEnd('\r').Split('\t')).Where(c => c.Length >= 7).ToList();
            int Expected(int slot, MethodBase transpiler, MethodBase target)
            {
                var row = table.SingleOrDefault(c => c[0] == slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sc.True(row != null && row[2] == HookHub.MethodKey(transpiler) && row[3] == HookHub.TargetKey(target) && row[5] == "reported",
                        "TwinCells.Transpilers.tsv row " + slot + " is " + HookHub.MethodKey(transpiler) + " on " + HookHub.TargetKey(target) + " (reported): " + (row == null ? "missing" : string.Join(" | ", row.Take(6))));
                return row != null && int.TryParse(row[4], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : -1;
            }

            var doorsT = M(csf, "RewriteRemoteDoorCalls");
            var weaponT = M(csf, "RewriteRemoteWeaponEquip");
            int e10 = Expected(10, observe, onDie), e7 = Expected(7, replace, onDie), e9 = Expected(9, doorsT, doors), e11 = Expected(11, weaponT, weapon);
            // M1 B11b: the owners and order of the two transpilers on Hook_Mob_onDie from build/patch-targets.txt (this build's rows)
            var pt = BuildPatchTargets(out var ptWhy);
            sc.True(pt != null, "build/patch-targets.txt is this build's data: " + ptWhy);
            string[]? Install(string part, MethodBase transpiler)
            {
                var rows = (pt ?? new List<string[]>()).Where(c => c.Length == 9 && c[0] == part && c[1] == "transpiler" && c[2] == HookHub.TargetKey(onDie) && c[3] == HookHub.MethodKey(transpiler)).ToList();
                sc.Equal(1, rows.Count, "build/patch-targets.txt has one " + part + " transpiler install of " + HookHub.MethodKey(transpiler) + " on Hook_Mob_onDie");
                return rows.Count == 1 ? rows[0] : null;
            }

            var csfRow = Install("19-SyncFixes", observe);
            var p16Row = Install("16-ShrineDeath", replace);
            string[]? Ids(string col) => col == "-" ? null : col.Split(',');
            int Prio(string col) => int.Parse(col, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture);
            sc.True(csfRow != null && p16Row != null && Ids(p16Row[7]) is { } after16 && after16.Contains(csfRow[4]),
                    "part 16's after (patch-targets.txt column 8: " + (p16Row?[7] ?? "?") + ") names CoopSyncFixes' transpiler owner on Hook_Mob_onDie (" + (csfRow?[4] ?? "?") + ")");
            sc.Equal(global::ShrineLateDeathPatch.Owner, p16Row?[4], "part 16's transpiler owner in the build data is ShrineLateDeathPatch.Owner");
            var order = csfRow == null || p16Row == null ? new List<MethodInfo>() : PatchProcessor.GetSortedPatchMethods(onDie, new[]
            {
                new Patch(replace, 0, p16Row[4], Prio(p16Row[5]), Ids(p16Row[6]), Ids(p16Row[7]), false),
                new Patch(observe, 1, csfRow[4], Prio(csfRow[5]), Ids(csfRow[6]), Ids(csfRow[7]), false),
            });
            sc.Seq(new[] { observe.Name, replace.Name }, order.Select(x => x.Name), "Harmony order on Hook_Mob_onDie: CSF's transpiler first, then part 16's (its after = CSF's owner, ShrineLateDeathPatch.cs:144; both from build/patch-targets.txt)");
            var bridge = p16.GetField("FFFNativeBridge", F)!;
            var saved = bridge.GetValue(null);
            try
            {
                // part 16's transpiler matches the bridge its Initialize binds (ShrineLateDeathPatch.cs:131: CSF's EliteInvokeOriginalDeath)
                bridge.SetValue(null, invokeOriginal);
                var original = PatchProcessor.GetOriginalInstructions(onDie);
                sc.Equal(1, original.Count(x => x.Calls(nativeOrig)), "Hook_Mob_onDie's original instructions call orig_onDie.Invoke once");
                var chained = original;
                var counts = new List<string>();
                foreach (var t in order)
                {
                    chained = Run(t, chained);
                    counts.Add(t.Name + "=" + chained.Count(x => x.Calls(t == observe ? invokeOriginal : dispatch)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                sc.Seq(new[] { observe.Name + "=" + e10, replace.Name + "=" + e7 }, counts, "the chain's helper calls equal the table: CSF's output calls EliteInvokeOriginalDeath " + e10 + " time(s) (slot 10), part 16's output on it calls DispatchNativeOriginal " + e7 + " time(s) (slot 7)");
                sc.Equal(0, chained.Count(x => x.Calls(invokeOriginal) || x.Calls(nativeOrig)), "after the chain no call of EliteInvokeOriginalDeath or orig_onDie.Invoke is left on that site");
                string alone = "none";
                try { Run(replace, PatchProcessor.GetOriginalInstructions(onDie)); }
                catch (InvalidOperationException e) { alone = e.Message; }
                sc.Equal("Exactly one composed FFF native death call required", alone, "part 16 alone on the original instructions fails closed: its count exists only on CSF's output");
                var d = Run(doorsT, PatchProcessor.GetOriginalInstructions(doors));
                sc.Equal(e9, d.Count(x => x.Calls(M(csf, "ReplayRemoteDoorOpen"))), "slot 9: InteractionSync::ApplyRemoteDoorEvents, the table's " + e9 + " door open call(s) replaced by ReplayRemoteDoorOpen");
                var w = Run(weaponT, PatchProcessor.GetOriginalInstructions(weapon));
                sc.Equal(e11, w.Count(x => x.Calls(M(csf, "EquipRemoteWeaponOnce"))), "slot 11: ModEntry::ApplyRemoteWeaponUpdate, the table's " + e11 + " equip call(s) replaced by EquipRemoteWeaponOnce");
            }
            finally
            {
                bridge.SetValue(null, saved);
            }
            // M1 B10b (gap G9-B10-2): part 17's CaptureCreator (slot 8, 1) alone on ConsumeIncomingMobRegistry's original instructions, with
            // the replica creator its Install binds (ShrineReplicaPatch.cs:105, MobsSynchronization.TryCreateClientMobReplica): one call of
            // RememberReplica is inserted after the one creator call (the helpers column of slot 8); install-once checks its live decision
            var p17 = typeof(global::ShrineReplicaPatch);
            var msType = asm.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
            var creator = msType.GetMethod("TryCreateClientMobReplica", F, null, new[] { typeof(string), typeof(double), typeof(double) }, null)!;
            var createField = p17.GetField("Create", F)!;
            var savedCreate = createField.GetValue(null);
            var consume = M(msType, "ConsumeIncomingMobRegistry");
            var captureT = M(p17, "CaptureCreator");
            int e8 = Expected(8, captureT, consume);
            try
            {
                createField.SetValue(null, creator);
                var captured = Run(captureT, PatchProcessor.GetOriginalInstructions(consume));
                sc.Equal(e8, captured.Count(x => x.Calls(M(p17, "RememberReplica"))), "slot 8: MobsSynchronization::ConsumeIncomingMobRegistry, the table's " + e8 + " RememberReplica call(s) after the one replica creator call");
                sc.Equal(1, captured.Count(x => x.Calls(creator)), "slot 8: the creator call itself stays");
            }
            finally
            {
                createField.SetValue(null, savedCreate);
            }
            var hub = sc.Hub();
            foreach (var (slot, sites) in new[] { (10, e10), (7, e7), (9, e9), (11, e11), (8, e8) })
                sc.One(hub, "^transpiler report for unknown slot " + slot + ": sites=" + sites + " \\(ignored\\)$", "the report of slot " + slot + " (the parts pass's Matched(slot, sites)) equals the table: sites=" + sites);
            sc.Equal(5, hub.Count(l => l.StartsWith("transpiler report", StringComparison.Ordinal)), "five reports, none from part 16 alone (it failed before its report)");
        }

        // P12: the direct installer is SteamInvite's worker parent. A concurrent Harmony owner
        // must keep its patch, even when the transaction rolls back.
        private static void DirectPrefix() =>
            new Harmony(WorkerParentOwner).Patch(Targets.Named("Direct"), prefix: new HarmonyMethod(typeof(Patches).GetMethod(nameof(Patches.PDirect))));

        private static string AdoptedPrefix => "^CoopSteamInviteFix adopted prefix " + K(Targets.Named("Direct")) + " " +
            Regex.Escape(WorkerParentOwner) + "::" + MK(typeof(Patches), nameof(Patches.PDirect)) + " \\(installed outside HookHub during its transaction\\)$";

        private static void Adoption(Sc sc, bool fail)
        {
            var unrelated = new Harmony("twincells.g10.direct");
            World.PlanFor(18).AfterInit = e =>
            {
                DirectPrefix();
                if (fail)
                {
                    unrelated.Patch(Targets.Named("X2"), prefix: new HarmonyMethod(typeof(Patches).GetMethod(nameof(Patches.PX))));
                    throw new InvalidOperationException("stub SteamInvite failed after a direct patch");
                }
            };
            sc.Install();
            sc.One(sc.Hub(), AdoptedPrefix, "the adoption line");
            if (!fail)
            {
                ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [18] = Installed(18, 2, 0, 0, 1) }));
                ExpectSummary(sc, Sum(harmonyDelta: 1, adopted: 1));
                sc.Equal(5, Call(Targets.Named("Direct"), 1), "the adopted patch stays");
                sc.Equal(1, World.ExtraHits, "and runs");
            }
            else
            {
                ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [18] = Failed(18, "stub SteamInvite failed after a direct patch", "rollback complete \\(2/2 steps\\)") }));
                sc.True(!Patched(Targets.Named("Direct")), "the adopted patch is rolled back with the module");
                sc.None(sc.Hub(), " adopted .* " + Regex.Escape(unrelated.Id) + "::", "a foreign owner is never adopted");
                sc.True(Patched(Targets.Named("X2"), unrelated.Id), "the foreign prefix survives the rollback");
                unrelated.UnpatchSelf();
            }
        }

        // ------------------------------------------------------------ counters (D-M1-03)
        private static void CounterTransparent(Sc sc)
        {
            var post = typeof(Patches).GetMethod(nameof(Patches.CountedPost))!;
            var skip = typeof(Patches).GetMethod(nameof(Patches.CountedSkip))!;
            sc.Overrides.Layout = DefaultLayout(
                "32\t-\t24-Combo\tpostfix\t" + HookHub.MethodKey(post) + "\t" + HookHub.TargetKey(Targets.Named("Value")),
                "33\t-\t24-Combo\tprefix\t" + HookHub.MethodKey(skip) + "\t" + HookHub.TargetKey(Targets.Named("Skipped")));
            World.PlanFor(24).AfterInit = e =>
            {
                HookHub.Patch(ModuleId.Combo, e.Harmony, Targets.Named("Value"), postfix: HookHub.Postfix(typeof(Patches), nameof(Patches.CountedPost)));
                HookHub.Patch(ModuleId.Combo, e.Harmony, Targets.Named("Skipped"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.CountedSkip)));
            };
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [24] = Installed(24, 3) }));
            sc.Equal(30, Call(Targets.Named("Value"), 3), "a counted postfix leaves __result unchanged");
            sc.Equal(1L, PatchCounters.Read(32), "and counts once");
            sc.Equal(-1, Call(Targets.Named("Skipped"), 2), "a counted skipping prefix keeps its skip and its __result");
            sc.Equal(1L, PatchCounters.Read(33), "and counts once");
            sc.Equal(25, Call(Targets.Of(24), 1), "a counted prefix leaves the result unchanged");
            sc.True(PatchCounters.IsInstalled(32, PatchCounters.Single) && PatchCounters.IsInstalled(33, PatchCounters.Single), "both marked installed");
        }

        private static void CounterPerTarget(Sc sc)
        {
            var multi = typeof(Patches).GetMethod(nameof(Patches.Multi))!;
            string key = HookHub.MethodKey(multi);
            sc.Overrides.Layout = DefaultLayout(
                "32\t0\t22-BossTarget\tdirect\t" + key + "\t-",
                "32\t1\t22-BossTarget\tprefix\t" + key + "\t" + HookHub.TargetKey(Targets.Named("MultiA")),
                "32\t2\t22-BossTarget\tprefix\t" + key + "\t" + HookHub.TargetKey(Targets.Named("MultiB")));
            World.PlanFor(22).AfterInit = e =>
            {
                HookHub.Patch(ModuleId.BossTarget, e.Harmony, Targets.Named("MultiA"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.Multi)));
                HookHub.Patch(ModuleId.BossTarget, e.Harmony, Targets.Named("MultiB"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.Multi)));
            };
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [22] = Installed(22, 3) }));
            Call(Targets.Named("MultiA"), 1);
            Call(Targets.Named("MultiA"), 1);
            for (int i = 0; i < 3; i++)
                Call(Targets.Named("MultiB"), 1);
            Patches.Multi(null!);
            sc.Equal(2L, PatchCounters.Read(32, 1), "sub-slot of target A (Harmony passes __originalMethod)");
            sc.Equal(3L, PatchCounters.Read(32, 2), "sub-slot of target B");
            sc.Equal(1L, PatchCounters.Read(32, 0), "direct: an ordinary C# call");
            sc.Equal(0L, PatchCounters.Read(32, PatchCounters.Unmatched), "nothing unmatched");
            sc.True(PatchCounters.IsInstalled(32, 1) && PatchCounters.IsInstalled(32, 2), "both sub-slots installed");
            HookHub.Unpatch(ModuleId.BossTarget, World.Entries[22]!.Harmony, Targets.Named("MultiA"), multi);
            sc.True(!PatchCounters.IsInstalled(32, 1) && PatchCounters.IsInstalled(32, 2), "an uninstall clears only its sub-slot");
        }

        private static void CountersDisabled(Sc sc)
        {
            sc.Env["TC_PATCH_COUNTERS_DISABLE"] = "1";
            sc.Install();
            sc.True(PatchCounters.Disabled, "counters disabled");
            sc.Equal(2, Call(Targets.Of(1), 1), "results unchanged");
            sc.Equal(1, World.Hits[1], "the patch ran");
            sc.Equal(0L, PatchCounters.Read(1), "but counted nothing");
            sc.Advance(6);
            ModuleHost.Frame(0.016);
            sc.None(sc.Hub(), "^hits ", "no hits line");
        }

        private static void CounterFiles(Sc sc, bool probe)
        {
            if (probe)
                sc.Env["COOP_PROBE"] = "1";
            sc.Install();
            long generation = 12;
            long channelFallbacks = 0;
            ModuleHost.ReadAliasObserver = () => (generation, channelFallbacks == 0, channelFallbacks);
            for (int i = 0; i < 3; i++)
                Call(Targets.Of(1), 0);
            sc.Advance(4);
            ModuleHost.Frame(0.016);
            sc.None(sc.Hub(), "^hits ", "no hits line before 5 s");
            generation += 3;
            channelFallbacks += 2;
            sc.Advance(2);
            ModuleHost.Frame(0.016);
            var key = Regex.Escape("CoopCorpseRotationFix/prefix/" + HookHub.TargetKey(Targets.Of(1)) + "/" + HookHub.MethodKey(typeof(Patches).GetMethod("P01")!));
            if (probe)
                sc.One(sc.Hub(), "^hits (.* )?" + key + "=\\+3( .*)?$", "the 5-s delta line (3 calls)");
            else
            {
                // The two Frame calls above also invoke each of the six frame stubs' counted targets.
                sc.Equal(3L, PatchCounters.Read(1), "three explicit calls");
                foreach (int row in FrameRows)
                    sc.Equal(2L, PatchCounters.Read(row), "two frame calls for row " + row);
                sc.One(sc.Hub(), "^hits changed=7 total=15$", "the 5-s player summary (3 explicit + 12 frame calls)");
                sc.None(sc.Hub(), "^hits .*?=\\+", "no per-key lines for players");
            }
            if (probe)
                sc.One(sc.Hub(), "^mob alias observer post-start notifications=3 generation=15 canCertify=False channelFallbacks=2$", "observer delta and channel fallback count");
            else
                sc.None(sc.Hub(), "^mob alias observer ", "observer totals require QA probe");
            sc.Advance(25);
            ModuleHost.Frame(0.016);
            if (probe)
            {
                sc.Equal(2, sc.FileWrites, "two files at 30 s");
                sc.True(sc.Files.TryGetValue(ModuleHost.CountersFile, out var c) && c.Count == ModuleTable.Count + 3 && c[0] == "# key\tslot\tsub\thits" &&
                    c[^1] == "# dualsense\t0\t0\t0\tNone", "counter table: header, one cell per module, unconfigured and pad capability");
                sc.True(sc.Files.TryGetValue(ModuleHost.InstallListFile, out var l) && l.Count == ModuleTable.Count + 2 &&
                    l[0].StartsWith("# module\tpart\tkind", StringComparison.Ordinal) && l[^1] == "# dualsense\t0\t0\t0\tNone",
                    "install list: header, one record per module and the matching pad capability");
                ModuleHost.AtExit();
                sc.Equal(4, sc.FileWrites, "written again at process exit");
            }
            else
            {
                ModuleHost.AtExit();
                sc.Equal(0, sc.FileWrites, "no QA files without COOP_PROBE=1");
            }
            ModuleHost.ReadAliasObserver = null;
        }

        // ------------------------------------------------------------ late install, takeover (1.3, 1.4 item 7)
        private static void LateInstall(Sc sc)
        {
            sc.Install();
            HookHub.Patch(ModuleId.Opt, World.Entries[20]!.Harmony, Targets.Named("Late"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PLate)));
            sc.One(sc.Hub(), "^CoopOpt late prefix " + K(Targets.Named("Late")) + " twincells\\.g10\\.r20::" + MK(typeof(Patches), nameof(Patches.PLate)) + "$", "the late line");
            sc.Equal(1, HookHub.InstallLines().Count(l => l.Split('\t')[8] == "late"), "the install list flags it late");
            sc.Equal(6, Call(Targets.Named("Late"), 1), "result");
            sc.Equal(1, World.ExtraHits, "the late patch runs");
        }

        private static void Takeover(Sc sc)
        {
            Action handler = Handlers.OnDraw;
            World.PlanFor(19).AfterInit = e => HookHub.AddEvent(ModuleId.SyncFixes, Events.DrawEvent, handler);
            World.PlanFor(21).AfterInit = e =>
            {
                HookHub.Remove(ModuleId.BossOutro, Events.DrawEvent, handler);
                HookHub.AddEvent(ModuleId.BossOutro, Events.DrawEvent, handler);
            };
            sc.Install();
            string rec = "native event:TwinCells\\.Tests\\.Parts\\.G10\\.Events::Draw TwinCells\\.Tests\\.Parts\\.G10\\.Handlers::OnDraw";
            sc.One(sc.Hub(), "^CoopBossOutroFix removed CoopSyncFixes's " + rec + " \\(takeover\\)$", "the takeover line");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Installed(19, 1, 0, 1), [21] = Installed(21, 1, 0, 1) }));
            sc.Equal(1, Events.DrawSubscribers, "one subscription left (the taker's)");
            // a run-time takeover of a Harmony patch: row 21 removes row 19's prefix through the Unpatch shape
            var p19 = typeof(Patches).GetMethod("P19")!;
            HookHub.Unpatch(ModuleId.BossOutro, World.Entries[19]!.Harmony, Targets.Of(19), p19);
            sc.One(sc.Hub(), "^CoopBossOutroFix removed CoopSyncFixes's prefix " + K(Targets.Of(19)) + " twincells\\.g10\\.r19::" + MK(typeof(Patches), "P19") + " \\(Unpatch; takeover\\)$", "the Unpatch takeover line");
            sc.True(!Patched(Targets.Of(19)), "the prefix is gone");
            var rb = HookHub.Rollback(ModuleId.SyncFixes);
            sc.True(rb.Complete && rb.Steps == 2 && rb.Done == 2, "CSF's rollback treats the taken-over records as done: " + rb.Text);
            sc.True(rb.Order.Count == 2 && rb.Order.All(o => o.StartsWith("noop ", StringComparison.Ordinal)), "both steps are no-ops: " + string.Join("; ", rb.Order));
            sc.Equal(1, Events.DrawSubscribers, "the taker's subscription stays");
            // reports that reach no slot (D-M1-22): logged, never thrown
            HookHub.Matched(99, 1);
            HookHub.Matched(4);
            sc.One(sc.Hub(), "^transpiler report for unknown slot 99: sites=1 \\(ignored\\)$", "unknown slot");
            sc.One(sc.Hub(), "^transpiler report without a slot: sites=4 \\(ignored; the build inserts the slot\\)$", "no slot");
        }

        // ------------------------------------------------------------ verifier and pins (revision 2: proxy-member-module, file-pin-mismatch)
        private static void ProxyMemberModule(Sc sc)
        {
            sc.Overrides.MissingProxyMembers = new Dictionary<ModuleId, int> { [ModuleId.Shrine] = 3 };
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [17] = "^CoopShrineFix 0\\.1\\.0-candidate failed: GameProxy members missing \\(3\\)$" }));
            ExpectSummary(sc, Sum(failed: new[] { 17 }));
            sc.True(!World.CreateOrder.Contains(17), "the module never runs");
            sc.Equal(ModuleState.Failed, State(17), "Failed in the pre-pass");
        }

        /// <summary>The two ModEntry calls in TwinCells.dll (D-M1-01, D-M1-02): ModuleHost.Install only after StartupGate.Run
        /// returned true (so a missing core GameProxy member, which makes Run return false, blocks every module as in M0),
        /// and ModuleHost.Frame as the first call of OnFrameUpdate, before the _ready test.</summary>
        private static void EntryCalls(Sc sc)
        {
            var asm = typeof(ModuleHost).Assembly;
            var entry = asm.GetType("DeadCellsMultiplayerMod.ModEntry", true)!;
            var init = entry.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
            var il = Il.Read(init);
            int run = il.FindIndex(i => i.Method?.DeclaringType?.FullName == "TwinCells.Startup.StartupGate" && i.Method.Name == "Run");
            int install = il.FindIndex(i => i.Method?.DeclaringType == typeof(ModuleHost) && i.Method.Name == "Install");
            sc.True(run >= 0 && install > run, "Initialize calls StartupGate.Run, then ModuleHost.Install (run=" + run + " install=" + install + ")");
            sc.Equal(1, il.Count(i => i.Method?.DeclaringType == typeof(ModuleHost)), "exactly one ModuleHost call in Initialize");
            if (run >= 0 && install > run)
            {
                var between = il.Skip(run + 1).Take(install - run - 1).Select(i => i.OpCode.Name).ToList();
                sc.True(between.Any(n => n!.StartsWith("brtrue", StringComparison.Ordinal) || n.StartsWith("brfalse", StringComparison.Ordinal)) && between.Contains("ret"),
                    "Install is reached only when Run returned true (branch and ret between them: " + string.Join(" ", between) + ")");
                var installMethod = il[install].Method!;
                sc.Equal("ModCore.Mods.ModBase", installMethod.GetParameters().Single().ParameterType.FullName, "Install(this) takes the ModBase entry");
            }

            int setInstance = il.FindIndex(i => i.Method?.Name == "set_Instance");
            sc.True(setInstance >= 0 && setInstance < run, "Instance = this stays first (M0b order)");
            var frame = entry.GetMethod("OnFrameUpdate", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
            var fil = Il.Read(frame);
            int firstCall = fil.FindIndex(i => i.Method != null);
            int ready = fil.FindIndex(i => i.Field?.Name == "_ready");
            sc.True(firstCall >= 0 && fil[firstCall].Method!.DeclaringType == typeof(ModuleHost) && fil[firstCall].Method!.Name == "Frame", "the first call of OnFrameUpdate is ModuleHost.Frame");
            sc.True(ready > firstCall, "before the _ready test");
            sc.Equal(1, fil.Count(i => i.Method?.DeclaringType == typeof(ModuleHost)), "exactly one ModuleHost call in OnFrameUpdate");
            int others = entry.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(m => m != init && m != frame && m.GetMethodBody() != null)
                .Sum(m => Il.Read(m).Count(i => i.Method?.DeclaringType == typeof(ModuleHost)));
            sc.Equal(0, others, "no other ModEntry method calls ModuleHost");
        }

        // M1 B3c: the stubs ask the real EnvironmentPins.FileMatches of TwinCells.dll, which consults the override first
        private static bool Pin(string file) => TwinCells.Startup.EnvironmentPins.FileMatches(file);

        /// <summary>M1 B3c (D-M1-08): EnvironmentPins.FileMatches without the test override hashes the loaded file. The
        /// harness runs on the HarmonyX 2.16.1 of RefDir, the pinned 70E76478 file, so 0Harmony.dll matches; a pinned file
        /// that this process has not loaded does not (fail closed); a name without a pin throws; inside an InstallForTest run
        /// the override answers first.</summary>
        private static void FilePinsReal(Sc sc)
        {
            sc.True(ModuleHost.FileMatchesOverride == null, "no override outside an install run");
            sc.True(TwinCells.Startup.EnvironmentPins.FileMatches("0Harmony.dll"), "the loaded HarmonyX 2.16.1 (RefDir) matches its pin");
            sc.True(TwinCells.Startup.EnvironmentPins.FileMatches("0harmony.DLL"), "the file name is case-insensitive (memoised)");
            bool loaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => !a.IsDynamic && a.GetName().Name == "ModCore.Common");
            sc.Equal(loaded, TwinCells.Startup.EnvironmentPins.FileMatches("ModCore.Common.dll"), "ModCore.Common.dll: false unless loaded (loaded=" + loaded + ")");
            bool threw = false;
            try { TwinCells.Startup.EnvironmentPins.FileMatches("Other.dll"); }
            catch (ArgumentException) { threw = true; }
            sc.True(threw, "a file without a pin throws");
            sc.True(TwinCells.Startup.EnvironmentPins.PinOf("0Harmony.dll") == TwinCells.Startup.EnvironmentPins.Harmony70E76478, "the pin table");
            sc.Overrides.FileMatches = name => false;
            sc.Install(25);
            sc.True(!Pin("0Harmony.dll"), "inside the run the override answers first, before the memo");
        }

        private static void FilePinMismatch(Sc sc)
        {
            sc.Overrides.FileMatches = name => name != "0Harmony.dll";
            World.PlanFor(21).BeforeInit = e => { if (!Pin("0Harmony.dll")) throw new InvalidOperationException("CoopBossOutroFix requires the pinned HarmonyX build"); };
            World.PlanFor(25).BeforeInit = e => { if (!Pin("0Harmony.dll")) throw new InvalidOperationException("Pinned HarmonyX 2.16.1 file changed"); };
            // Row 9's stub throws from Initialize, so the host's failure path runs here. The real part 9 differs (M1 B6 fixes round 1,
            // finding "G10's file-pin-mismatch stub models a different reaction than the real part 9"): ChainCache.Install throws SRC's
            // text, CoopLoadFix.Initialize catches it and the module line says "installed ... harmony=0". G9's bound.Load runs the real
            // row 9 under the same seam (TestOverrides.FileMatches) and pins that reaction per check site.
            World.PlanFor(9).BeforeInit = e => { if (!Pin("HashlinkSharp.dll") || !Pin("0Harmony.dll")) throw new InvalidOperationException("CoopLoadFix hook chain cache requires the exact Harmony of DCCM 35.13.5"); };
            World.PlanFor(20).AfterInit = e =>
            {
                if (!Pin("0Harmony.dll"))
                    e.Ctx.Log("host fast paths not installed: pinned file 0Harmony.dll changed");
                else
                    HookHub.Patch(ModuleId.Opt, e.Harmony, Targets.Named("Late"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PLate)));
            };
            World.PlanFor(7).AfterInit = e =>
            {
                if (!Pin("HashlinkSharp.dll"))
                    e.Ctx.Log("callback finalization off: pinned file HashlinkSharp.dll changed");
                else
                    HookHub.Patch(ModuleId.Frame, e.Harmony, Targets.Named("X1"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
            };
            sc.Install();
            const string none = "rollback complete \\(0/0 steps\\)";
            ExpectTerminals(sc, Defaults(new Dictionary<int, string>
            {
                [7] = Installed(7, 2),
                [9] = Failed(9, "CoopLoadFix hook chain cache requires the exact Harmony of DCCM 35\\.13\\.5", none),
                [21] = Failed(21, "CoopBossOutroFix requires the pinned HarmonyX build", none),
                [25] = Failed(25, "Pinned HarmonyX 2\\.16\\.1 file changed", none),
            }));
            ExpectSummary(sc, Sum(failed: new[] { 9, 21, 25 }, harmonyDelta: 1));
            sc.One(sc.Modules(), "^CoopOpt: host fast paths not installed: pinned file 0Harmony\\.dll changed$", "a dependent sub-feature off, with its text; the module installs");
            sc.True(!Patched(Targets.Named("Late")), "the sub-feature's patch is absent");
            sc.True(Patched(Targets.Named("X1"), World.OwnerOf(7)), "a module whose pinned file matches is unaffected");
            sc.True(ModuleHost.FileMatchesOverride != null, "the override is in force for the run");
        }

        private static void BuildData(Sc sc)
        {
            sc.Overrides.MissingBuildData = new[] { ModuleHost.TranspilersResource };
            sc.Install();
            ExpectTerminals(sc, Enumerable.Range(1, ModuleTable.Count).ToDictionary(n => n, n => "^" + P(n) + " " + Ver(n) + " failed: build data missing \\(TwinCells\\.Transpilers\\.tsv\\)$"));
            sc.Equal(0, World.CreateOrder.Count, "no built module runs without its build data");
            ModuleHost.ReadBuildData(_ => null, out var rows, out var layout, out var missing);
            sc.True(rows.Count == 0 && layout.SlotCount == 0 && missing.SequenceEqual(new[] { ModuleHost.TranspilersResource, ModuleHost.PatchMethodsResource }), "both resources absent");
            var tLine = "1\t08-Inventory\tA.B::C\tA.B::D()\t2\treported\t-";
            var pLines = DefaultLayoutLines();
            ModuleHost.ReadBuildData(n => n == ModuleHost.TranspilersResource ? new[] { "# header", tLine } : pLines, out rows, out layout, out missing);
            sc.True(rows.Count == 1 && rows[0].Slot == 1 && layout.SlotCount == ModuleTable.Count && missing.Count == 0, "both resources read");
            bool threw = false;
            try { ModuleHost.ReadBuildData(n => n == ModuleHost.TranspilersResource ? new[] { "1\t08-Inventory\tA.B::C\tA.B::D()\t0-2\treported\t-" } : pLines, out _, out _, out _); }
            catch (FormatException) { threw = true; }
            sc.True(threw, "a malformed row throws");
        }

        // ------------------------------------------------------------ the production entry (B3: notBuilt=30)
        // M1 B4b: the code table builds row 18 (CoopSteamInviteFix; its Create is in src/Platform/Parts/ModuleTable.Parts.cs,
        // handover G3-P-2), notBuilt=29. install-once runs the real part in this process: its Create, its Initialize
        // (SteamInviteRuntime.InitializeParent of TwinCells.SteamWorker.dll, next to TwinCells.dll: the worker's 21 parent
        // patches on TwinCells.dll's own legacy targets, its 6 transpilers asserting their exact counts on TwinCells.dll's IL)
        // and one frame (SteamInviteRuntime.Tick, no network session), with the build data of TwinCells.dll, so the adoption
        // net, the selfAsserted count (D-M1-24) and the module line of a real part are checked offline; then it rolls the
        // module back through HookHub (every adopted record) and checks that no patch of the worker's owner is left. The
        // worker's InitializeParent runs once per process, so install-once-switch switches row 18 off (TC_STEAM_INVITE_DISABLE)
        // instead of row 3. Steam is never called (no lobby, no overlay, no native steam_api64 load).
        internal const string WorkerParentOwner = "local.deadcells.steaminvite.parent.1";

        private static IReadOnlyList<string>? ReadDllResource(string name)
        {
            using var stream = typeof(ModuleHost).Assembly.GetManifestResourceStream(name);
            if (stream == null)
                return null;
            using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8);
            var lines = new List<string>();
            string? l;
            while ((l = reader.ReadLine()) != null)
                lines.Add(l);
            return lines;
        }

        // M1 B5a (handovers G4-P-1, G4-B5-1, G4-B5-2): the code table also builds rows 1 CorpseRotation, 2 DeadCamera and 14
        // Revive (notBuilt=26). install-once installs the real parts 1 and 2 on TwinCells.dll's own legacy DeadBase methods
        // (part 1's postfix, part 2's reported transpiler with its sites=5/5 decision, and HookHub's breadcrumb patches of
        // both: breadcrumbs=1 and 2), and part 14, whose native Hook_Entity.applyAttackResult subscription cannot be made
        // without the HashLink VM (GameProxy's add accessor calls HaxeProxyHelper.AddHook, which reads the VM's module): it
        // fails closed with nothing journaled (rollback 0/0) and nothing left. Every built row's Create gives the entry's own
        // Initialize (and, for the frame row 18, OnFrameUpdate) as its delegates (G4-B5-1, CheckCreates). The real parts are
        // rolled back through HookHub at the end. install-once-switch switches every built row off (part 1 by its canonical
        // switch, part 2 and part 14 by a promoted alias, part 18 by its canonical switch: SteamInviteRuntime.InitializeParent
        // and the parts' own Published flags make a second install in one process a no-op) and the unbuilt row 19 too, whose
        // Off line proves pre-pass rule 3 (a switched-off row is Off before it is NotBuilt, G4-B5-2); with every built row off
        // nothing is patched on the two DeadBase targets (no part patch and no breadcrumb patch, port review 0.2
        // finding 11).
        // M1 B5b: the code table also builds rows 3 Diag and 5 DownedAnchor (notBuilt=24). install-once installs part 3's 43
        // Harmony entries on its 23 legacy and DCCM targets (owner CoopDiag.U13; its watchdog timer starts, as in Alpha2) and part
        // 5's prefix and postfix on ModEntry.ResolveLocalDownedAnchor, checks their owners and install records, and rolls both
        // back through HookHub (43 and 2 steps); install-once-switch switches part 3 off by its canonical switch and part 5 by
        // its promoted alias (off=7 with row 19, notBuilt=23).
        private const string CorpseOwner = "CoopCorpseRotationFix.LocalLandedBody.20261109";
        private const string CameraOwner = "CoopDeadCameraFix.CurrentDownedTarget.20261109";

        // M1 B5b: parts 3 and 5 (owners from SRC CoopDiagRules.cs:15 and DownedAnchorPatch.cs:30)
        private const string DiagOwner = "CoopDiag.U13";
        private const string AnchorOwner = "CoopDownedAnchorFix.SupportedAnchor.20261109";

        // M1 B6a: the code table also builds rows 4 DialogPresence, 6 Flint, 8 Inventory and 9 Load (notBuilt=20). install-once
        // installs part 4's postfix (Last) on ModEntry.OnFrameUpdate (next to part 3's heartbeat postfix), part 6's prefix on
        // KingWeaponSupport.RequiresVisualOnlyRemoteReplay (3 parameters), part 8's three reported transpilers on NetNode (their
        // sites=1/1 decisions) and part 9's prefix (Last) on the DCCM-internal HashlinkHookManager.HookEntry (its three DCCM
        // framework file checks pass on RefDir's pinned files: HashlinkSharp.dll and 0Harmony.dll through EnvironmentPins.FileMatches),
        // checks their owners and install records, and rolls them back through HookHub (1, 1, 3 and 1 steps); install-once-switch
        // switches parts 4 and 8 off by their canonical switches and parts 6 and 9 by their aliases (off=11 with row 19,
        // notBuilt=19). Gap G5-B6-2: part 14's offline failure is pinned to its cause (the native add accessor through
        // HookHub.AddEvent), not to any text.
        private const string DialogOwner = "CoopDialogPresenceFix.LivePartner.20261110";
        private const string FlintOwner = "CoopFlintFix.BehemothHammer.20261108";
        private const string InventoryOwner = "CoopInventoryFix.PendingSlots.20261108";
        private const string LoadOwner = "CoopLoadFix.ChainCache.20261110";

        private static MethodBase FlintTarget() => typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.Ghost.KingWeaponSupport", true)!.GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Single(x => x.Name == "RequiresVisualOnlyRemoteReplay" && x.GetParameters().Length == 3);

        private static MethodBase[] InventoryTargets()
        {
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var n = typeof(ModuleHost).Assembly.GetType("NetNode", true)!;
            return new MethodBase[] { n.GetMethods(F).Single(x => x.Name == "HandleLine"), n.GetMethods(F).Single(x => x.Name == "TryConsumeRemoteWeaponSnapshots"), n.GetMethods(F).Single(x => x.Name == "ClearRemoteRoomMarkers") };
        }

        /// <summary>Part 9's DCCM-internal target, or null while ModCore is not loaded (then nothing can patch it).</summary>
        private static MethodBase? LoadTarget() => AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "ModCore")?.GetType("ModCore.Hooks.HashlinkHookManager", true)!.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly).Single(x => x.Name == "HookEntry");

        private static bool LoadPatched() { var m = LoadTarget(); return m != null && Patched(m); }

        // M1 B6b: the code table also builds rows 11 MobRegistration, 12 Network, 13 Perf and 15 RuneDrop (notBuilt=16).
        // install-once installs part 11's reported transpiler on MobsSynchronization.AddTrackedMobLocked and part 15's on
        // CoopAdvancedHardening.ApplyPendingPermanentProgress (their sites=1/1 decisions, slots 5 and 6), part 12's prefix on the
        // closed NetNode.LatestValueQueue<(int,int),MobMoveSnapshot>.Upsert and part 13's one prefix on BossSyncHelpers.IsBossMob
        // and IsBossEncounterCombatant (two installed records), checks their owners, install records and Ready flags, and rolls
        // them back through HookHub (1, 1, 2 and 1 steps); install-once-switch switches parts 11 and 13 off by their canonical
        // switches and parts 12 and 15 by their aliases (off=15 with row 19, notBuilt=15).
        private const string MobRegOwner = "CoopMobRegistrationFix.PositiveIdentity.20261108";
        private const string NetworkOwner = "CoopNetworkFixes.MobMoveQueue.20261108";
        private const string PerfOwner = "CoopPerfFix.BossQuery.20261110";
        private const string RuneOwner = "CoopRuneDropFix.RemoteLadderLifecycle.20261108";
        private const BindingFlags AnyDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static MethodBase MobRegTarget() => typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!.GetMethods(AnyDeclared).Single(x => x.Name == "AddTrackedMobLocked");

        private static MethodBase NetworkTarget()
        {
            var asm = typeof(ModuleHost).Assembly;
            var closed = asm.GetType("NetNode+LatestValueQueue`2", true)!.MakeGenericType(typeof(ValueTuple<int, int>), asm.GetType("NetNode+MobMoveSnapshot", true)!);
            return closed.GetMethods(AnyDeclared).Single(x => x.Name == "Upsert");
        }

        private static MethodBase[] PerfTargets()
        {
            var t = typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!;
            return new MethodBase[] { t.GetMethods(AnyDeclared).Single(x => x.Name == "IsBossMob"), t.GetMethods(AnyDeclared).Single(x => x.Name == "IsBossEncounterCombatant") };
        }

        private static MethodBase RuneTarget() => typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening", true)!.GetMethods(AnyDeclared).Single(x => x.Name == "ApplyPendingPermanentProgress");

        private static bool B6bPatched() => Patched(MobRegTarget()) || Patched(NetworkTarget()) || PerfTargets().Any(x => Patched(x)) || Patched(RuneTarget());

        // M1 B7a: the code table also builds rows 21 BossOutro, 22 BossTarget (both frame rows), 23 BranchVisibility and 24 Combo
        // (notBuilt=12). install-once installs part 22's postfix on MobsSynchronization.TryClearHostMobInvalidPlayerTargets and
        // its prefixes on GhostHero.DisposeKingRuntime and the two ModEntry.DisposeClientSlot* (one multi-target method, a
        // counter sub-slot per target) and part 23's four postfixes and its one transpiler on two targets (slots 13 and 14, gap
        // G3-P-4: each install decides its own slot). Parts 21 and 24 subscribe native hooks (Hook_Behemoth.tryToPreventDeath;
        // Hook_Mob.onDirectHitFromHero and, with Part B, two more) after their Harmony patches: offline the GameProxy add
        // accessor needs the HashLink VM, as part 14's does, so both fail closed there with their Harmony patches undone by
        // their own catch through HookHub.Unpatch (rollback 3/3 and 8/8 steps, nothing left). Their gates and part 4's (gap
        // G6-B7-3) are built inside their own module's call, so TC_QA_FAULT=<Part>@gate:<owner> arms them (checklist K6).
        // install-once-switch switches parts 21 and 23 off by their canonical switches and 22 and 24 by their aliases.
        private const string OutroOwner = "CoopBossOutroFix.Outro.20261112";
        private const string NemesisOwner = "CoopBossTargetFix.Nemesis.20261112";
        private const string BranchOwner = "CoopBranchVisibilityFix.Branch.20261112";
        private const string ComboOwner = "CoopComboFix.20261112";

        private static Type Legacy(string name) => typeof(ModuleHost).Assembly.GetType(name, true)!;

        private static MethodBase LegacyMethod(string type, string name) => Legacy(type).GetMethods(AnyDeclared).Single(x => x.Name == name);

        private const string MsType = "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization";

        private static MethodBase[] OutroTargets() => new[] { LegacyMethod(MsType, "ShouldProcessClientVisualState"), LegacyMethod(MsType, "RunWithAuthoritativeClientMobDie"), LegacyMethod(MsType, "TryQueueClientMobAttack") };

        private static MethodBase NemesisClear() => LegacyMethod(MsType, "TryClearHostMobInvalidPlayerTargets");

        private static MethodBase[] NemesisDisposers() => new[] { LegacyMethod("DeadCellsMultiplayerMod.GhostHero", "DisposeKingRuntime"), LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "DisposeClientSlot"), LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "DisposeClientSlotForSubLevelTransition") };

        private static MethodBase[] BranchPostfixTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "ComputeLevelBranchToken"), LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "ShouldKeepRemoteKingVisibleInRoom"), LegacyMethod("DeadCellsMultiplayerMod.KingHead.Kinghead", "UpdateHeadFxWithKingContext"), DiagFrameTarget() };

        private static MethodBase[] BranchTranspilerTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "ApplyRemoteDownedGhostPositions"), LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "FindNearestReviveTarget") };

        private static MethodBase[] ComboTargets() => new[] { LegacyMethod(MsType, "TryReplayIncomingSpecialHitReaction"), LegacyMethod(MsType, "TryApplyHostBossFinishingHit"), LegacyMethod(MsType, "ReadAttackIntentDamage"), LegacyMethod("NetNode", "RejectIncompatiblePeer") };

        private static bool OwnerPatched(string owner) => Harmony.GetAllPatchedMethods().Any(mm => Patched(mm, owner));

        // M1 B7b: the code table also builds rows 26 Nameplate, 27 Pad and 29 ReviveCost (notBuilt=9). install-once installs part 26's two
        // postfixes on GhostHero.GetNicknameScale and UpdateLabels (Priority.Last) and part 29's prefix on ModEntry.ShowReviveHintFor, its
        // prefix and postfix on TryConsumeOneFlask and its postfix on ConsumeRemoteDownedStates. Part 27 subscribes three native hooks
        // only (no Harmony): offline the GameProxy add accessor of Hook__Options.load needs the HashLink VM, as part 14's does, so it fails
        // closed at its first subscription with nothing recorded (0/0 steps). Before that it read its data root: install-once hands
        // ModuleHost a TwinCells data root <report>/g10-pad-data/TwinCells beside an old marker <report>/g10-pad-data/CoopPack/
        // CoopPadFix.state, so D-M1-16's fallback must give part 27 the CoopPack folder (its StatePath), reading and never writing the old
        // marker. The gates of parts 26 and 29 and part 27's load gate are built in their own module's call (checklist K6) and the QA gate
        // fault arms each; part 27's PadFixGate is the reviewed FaultGate subclass of gap G2-B7-1 (its live Tripped field, true once at
        // the trip, as SRC PadFixRules.cs:271-288 and G9 rules.PadRules' old gate checks). install-once-switch switches parts 26 and 29 off
        // by their canonical switches and 27 by its alias.
        private const string NameplateOwner = "CoopNameplateFix.Nameplate.20261112";
        private const string ReviveCostOwner = "CoopReviveCostFix.ReviveCost.20261112";

        private static MethodBase[] NameplateTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.GhostHero", "GetNicknameScale"), LegacyMethod("DeadCellsMultiplayerMod.GhostHero", "UpdateLabels") };

        private static MethodBase[] ReviveCostTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "ShowReviveHintFor"), LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "TryConsumeOneFlask"), LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "ConsumeRemoteDownedStates") };

        /// <summary>M1 B7b: the data folders of install-once's D-M1-16 check, in the G10 child's working folder (its -ReportDir).</summary>
        private static string PadDataDir => System.IO.Path.Combine(Environment.CurrentDirectory, "g10-pad-data");

        private const string OldPadMarker = "CoopPadFix-state-1\ndpad=kept-movement\nbefore=0\nafter=0\nutc=2026-11-12T00:00:00.0000000Z\n";

        /// <summary>M1 B7a (checklist K6, gap G6-B7-3): a part's static FaultGate holder, read by name (test code), and the module
        /// row whose call built it (FaultGate.Module; 0 = built outside every module call).</summary>
        private static FaultGate? PartGate(Type t, string field) => t.GetField(field, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as FaultGate;

        /// <summary>M1 B7a (gap G6-B7-1 of offline verification): each real reported transpiler's helpers column of
        /// build/transpilers.tsv (the TwinCells.Transpilers.tsv the DLL embeds) equals the part methods its output calls on that
        /// target: the call/callvirt operands Harmony's current instructions add to the original's whose declaring type is a type
        /// of the row's part (the declaring types of its build/patch-methods.tsv rows and the transpiler's own type). So a helper
        /// row moved onto another listed method of the part (Committed -> AppendCommitted) or a missing or extra helper fails.
        /// GetCurrentInstructions re-runs the transpilers: the reports are later reports, compared and logged only (equal here).</summary>
        private static void CheckTranspilerHelpers(Sc sc, IDictionary<int, MethodBase> targets)
        {
            var tsv = (ReadDllResource("TwinCells.Transpilers.tsv") ?? new List<string>()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal)).Select(l => l.TrimEnd('\r').Split('\t')).Where(c => c.Length >= 7).ToList();
            var methods = (ReadDllResource("TwinCells.PatchMethods.tsv") ?? new List<string>()).Select(l => l.TrimEnd('\r').Split('\t')).Where(c => c.Length >= 6 && c[4].Contains("::", StringComparison.Ordinal)).ToList();
            foreach (var kv in targets)
            {
                var row = tsv.FirstOrDefault(c => c[0] == kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture) && c[5] == "reported");
                sc.True(row != null, "the reported transpilers.tsv row " + kv.Key + " is in the build data");
                if (row == null)
                    continue;
                sc.Equal(row[3], HookHub.TargetKey(kv.Value), "row " + kv.Key + " names the target the check reads");
                var partTypes = new HashSet<string>(methods.Where(c => c[2] == row[1]).Select(c => c[4].Substring(0, c[4].IndexOf("::", StringComparison.Ordinal))), StringComparer.Ordinal)
                {
                    row[2].Substring(0, row[2].IndexOf("::", StringComparison.Ordinal)),
                };
                List<string> Owned(IEnumerable<CodeInstruction> list) => list.Where(i => (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && i.operand is MethodBase mb && mb.DeclaringType != null &&
                                                                                       partTypes.Contains(mb.DeclaringType.FullName ?? ""))
                                                                              .Select(i => HookHub.MethodKey((MethodBase)i.operand)).ToList();
                var added = Owned(PatchProcessor.GetCurrentInstructions(kv.Value));
                foreach (var o in Owned(PatchProcessor.GetOriginalInstructions(kv.Value)))
                    added.Remove(o);
                var want = row[6] == "-" ? new List<string>() : row[6].Split(',').ToList();
                sc.Seq(want.OrderBy(x => x, StringComparer.Ordinal).ToList(), added.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
                       "slot " + kv.Key + "'s helpers column equals the part methods its output calls on " + row[3]);
            }
        }

        private static List<string> DiagTargets() => Harmony.GetAllPatchedMethods().Where(mm => Patched(mm, DiagOwner)).Select(mm => HookHub.TargetKey(mm)).ToList();

        private static MethodBase DiagFrameTarget() => typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.ModEntry", true)!.GetMethod("OnFrameUpdate", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, new[] { typeof(double) }, null)!;

        private static MethodBase AnchorMethod() => typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.ModEntry", true)!.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Single(x => x.Name == "ResolveLocalDownedAnchor");

        private static MethodBase DeadBaseMethod(string name)
        {
            var t = typeof(ModuleHost).Assembly.GetType("DeadCellsMultiplayerMod.DeadBase", true)!;
            return t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Single(x => x.Name == name);
        }

        private static List<string> OwnersOn(MethodBase m, string kind)
        {
            var info = Harmony.GetPatchInfo(m);
            if (info == null)
                return new List<string>();
            var list = kind switch { "prefix" => info.Prefixes, "postfix" => info.Postfixes, "transpiler" => info.Transpilers, _ => info.Finalizers };
            return list.Select(p => p.owner).OrderBy(o => o, StringComparer.Ordinal).ToList();
        }

        /// <summary>G4-B5-1: the typed delegates each built row's Create returns are the entry's own methods (a Create that
        /// returned a no-op frame or a stand-in Initialize would pass every install line).</summary>
        private static void CheckCreates(Sc sc)
        {
            var entries = new Dictionary<int, Type>
            {
                [1] = typeof(global::CoopCorpseRotationFix), [2] = typeof(global::CoopDeadCameraFix), [3] = typeof(global::CoopDiag), [4] = typeof(global::CoopDialogPresenceFix), [5] = typeof(global::CoopDownedAnchorFix),
                [6] = typeof(global::CoopFlintFix), [8] = typeof(global::CoopInventoryFix), [9] = typeof(global::CoopLoadFix),
                [11] = typeof(global::CoopMobRegistrationFix), [12] = typeof(global::CoopNetworkFixes), [13] = typeof(global::CoopPerfFix), [15] = typeof(global::CoopRuneDropFix),
                [14] = typeof(global::CoopReviveFix), [18] = typeof(global::CoopSteamInviteFix),
                [21] = typeof(global::CoopBossOutroFix), [22] = typeof(global::CoopBossTargetFix), [23] = typeof(global::CoopBranchVisibilityFix), [24] = typeof(global::CoopComboFix),
                [26] = typeof(global::CoopNameplateFix), [27] = typeof(global::CoopPadFix), [29] = typeof(global::CoopReviveCostFix),
                // M1 B8b: rows 7 and 10 (B8a's, not listed here until now) and rows 28 and 30
                [7] = typeof(global::CoopFrameFix), [10] = typeof(global::CoopLobby), [28] = typeof(global::CoopPartyHud), [30] = typeof(global::CoopTransitionGate),
                // M1 B9a: rows 16 (the game-init row) and 17
                [16] = typeof(global::CoopShrineDeathFix), [17] = typeof(global::CoopShrineFix),
                // M1 B9b: row 25
                [25] = typeof(global::CoopDeathSoundFix),
                // M1 B10a: row 19 (a frame row)
                [19] = typeof(global::CoopSyncFixes),
                // M1 B11-pre: row 20 (integrated after row 19 in B11a)
                [20] = typeof(global::CoopOpt),
                [31] = typeof(global::TwinCells.CoopGuide.CoopGuidePart),
            };
            // M1 B9a (gap G8-B9-1 of offline verification): the map is tied to the built set, so a batch that builds a row and
            // forgets its entry here (or lists a row that is not built) fails instead of skipping the check silently
            var builtRows = Enumerable.Range(1, ModuleTable.Count).Where(n => ModuleTable.Row((ModuleId)n).Built).ToList();
            sc.Seq(builtRows, entries.Keys.OrderBy(k => k).ToList(), "CheckCreates lists exactly the rows the code table builds");
            var frameRows = new[] { 18, 19, 21, 22, 27, 31 };
            var gameInitRows = new[] { 16 };   // M1 B9a: row 16 is the one game-init row (ModuleTable)
            foreach (var kv in entries)
            {
                var row = ModuleTable.Row((ModuleId)kv.Key);
                var inst = row.Create!(new ModuleContext(row, null, _ => { }));
                sc.True(inst.Entry != null && inst.Entry.GetType() == kv.Value, "row " + kv.Key + " Create makes a " + kv.Value.Name);
                sc.True(inst.Initialize.Method == kv.Value.GetMethod("Initialize", Type.EmptyTypes) && ReferenceEquals(inst.Initialize.Target, inst.Entry),
                        "row " + kv.Key + " Initialize is the entry's own Initialize: " + inst.Initialize.Method.DeclaringType?.Name + "." + inst.Initialize.Method.Name);
                if (frameRows.Contains(kv.Key))
                    sc.True(inst.Frame != null && inst.Frame.Method == kv.Value.GetMethod("OnFrameUpdate", new[] { typeof(double) }) && ReferenceEquals(inst.Frame.Target, inst.Entry),
                            "row " + kv.Key + " frame is the entry's own OnFrameUpdate: " + inst.Frame?.Method.DeclaringType?.Name + "." + inst.Frame?.Method.Name);
                else if (gameInitRows.Contains(kv.Key))
                {
                    // M1 B9a: the entry's own IOnGameInit.OnGameInit (its explicit implementation, as SRC CoopShrineDeathFix.cs:16)
                    var map = kv.Value.GetInterfaceMap(typeof(global::ModCore.Events.Interfaces.Game.IOnGameInit));
                    sc.True(inst.Frame == null && inst.GameInit != null && map.TargetMethods.Length == 1 && inst.GameInit.Method == map.TargetMethods[0] && ReferenceEquals(inst.GameInit.Target, inst.Entry),
                            "row " + kv.Key + " game init is the entry's own IOnGameInit.OnGameInit and it has no frame delegate: " + inst.GameInit?.Method.DeclaringType?.Name + "." + inst.GameInit?.Method.Name);
                }
                else
                    sc.True(inst.Frame == null && inst.GameInit == null, "row " + kv.Key + " has no frame or game-init delegate (no events)");
            }

            // M1 B7b (migration design 1.3 ModuleContext, D-M1-16): row 27's Create hands the entry the context it was given (CoopPadFix.Context,
            // which Initialize reads for its data root); a Create that dropped it would leave the part on another context
            var padRow = ModuleTable.Row(ModuleId.Pad);
            var padCtx = new ModuleContext(padRow, null, _ => { });
            padRow.Create!(padCtx);
            sc.True(ReferenceEquals(global::CoopPadFix.Context, padCtx), "row 27's Create hands its ModuleContext to CoopPadFix.Context");
        }

        /// <summary>M1 B7a: install-once's checks of the real parts 21-24, of the FaultGate holders built inside their module's
        /// call (checklist K6; gap G6-B7-3 for parts 4 and 24) and of every real reported transpiler's helpers column (gap
        /// G6-B7-1). Runs after the install, before the rollbacks.</summary>
        private static void B7aInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            // part 21: its three Harmony patches were made, then the native add accessor failed (offline: no HashLink VM, as part
            // 14's); its own catch removed the handler it never added (the remove accessor fails the same way) and undid the
            // three patches through HookHub.Unpatch, so the module rollback finds nothing installed
            var l21 = lines.Where(l => l.StartsWith("21\t", O)).ToList();
            sc.True(l21.Count == 3 && l21.All(l => !l.Contains("\tinstalled\t", O) && !l.Contains("\tnative\t", O)), "part 21: three Harmony records, none left installed, no native record: " + string.Join(" | ", l21));
            var e21 = global::BossOutroPatch.InitializationError ?? "";
            sc.True(e21.StartsWith("Object reference not set to an instance of an object.", O) && e21.Contains("; hook rollback: ", O) && !global::BossOutroPatch.Ready,
                    "part 21 failed at its native subscription (the add and the remove accessor): " + e21);
            sc.True(OutroTargets().All(t => !Patched(t)), "part 21 left no patch on its three targets");
            // part 22: the postfix and the three prefixes (one method on the two DisposeClientSlot* targets)
            sc.Seq(new[] { NemesisOwner }, OwnersOn(NemesisClear(), "postfix"), "part 22's postfix on MobsSynchronization.TryClearHostMobInvalidPlayerTargets");
            foreach (var d in NemesisDisposers())
                sc.Seq(new[] { NemesisOwner }, OwnersOn(d, "prefix"), "part 22's prefix on " + HookHub.TargetKey(d));
            sc.Equal(4, lines.Count(l => l.StartsWith("22\t", O) && l.Contains("\tinstalled\t", O)), "part 22's four installed records");
            sc.True(global::CoopBossTargetPatch.Ready && !global::CoopBossTargetPatch.Disabled && global::CoopBossTargetPatch.InitializationError == null &&
                    global::CoopBossTargetPatch.PatchedTargets == 4 && global::CoopBossTargetPatch.ProxyPinMode == "core",
                    "part 22 is ready with four patched methods and ProxyPinMode core (D-M1-12): error " + (global::CoopBossTargetPatch.InitializationError ?? "none"));
            // part 22's BeforeDisposeSlot is one prefix on two targets (D-M1-03; both must fire until M4, project plan:1033): each
            // patched method counts on its own sub-slot. slot -1 makes both originals return at their first statement and the
            // prefix return before any game read (no records), so they run on an uninitialized ModEntry
            var slotRows = (ReadDllResource("TwinCells.PatchMethods.tsv") ?? new List<string>()).Select(l => l.Split('\t')).Where(c => c.Length >= 6 && c[2] == "22-BossTarget" && c[4] == "CoopBossTargetPatch::BeforeDisposeSlot").ToList();
            int SubOf(string name) { var r = slotRows.FirstOrDefault(c => c[5].Contains("::" + name + "(", O)); return r == null ? -1 : int.Parse(r[1], System.Globalization.CultureInfo.InvariantCulture); }
            int dSlot = slotRows.Count == 3 ? int.Parse(slotRows[0][0], System.Globalization.CultureInfo.InvariantCulture) : -1;
            int sSlot = SubOf("DisposeClientSlot"), sSub = SubOf("DisposeClientSlotForSubLevelTransition");
            sc.True(dSlot > 0 && sSlot > 0 && sSub > 0 && sSlot != sSub && slotRows.Any(c => c[1] == "0" && c[3] == "direct"), "part 22's counter rows: one slot, a direct sub 0 and one sub per target");
            if (dSlot > 0 && sSlot > 0 && sSub > 0)
            {
                var entry = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Legacy("DeadCellsMultiplayerMod.ModEntry"));
                var disposers = NemesisDisposers();
                long a0 = PatchCounters.Read(dSlot, sSlot), b0 = PatchCounters.Read(dSlot, sSub), z0 = PatchCounters.Read(dSlot, 0);
                disposers[1].Invoke(entry, new object[] { -1, false });
                sc.True(PatchCounters.Read(dSlot, sSlot) == a0 + 1 && PatchCounters.Read(dSlot, sSub) == b0 && PatchCounters.Read(dSlot, 0) == z0, "DisposeClientSlot counts on its own sub-slot " + dSlot + "/" + sSlot);
                disposers[2].Invoke(entry, new object[] { -1, false });
                sc.True(PatchCounters.Read(dSlot, sSlot) == a0 + 1 && PatchCounters.Read(dSlot, sSub) == b0 + 1 && PatchCounters.Read(dSlot, 0) == z0, "DisposeClientSlotForSubLevelTransition counts on its own sub-slot " + dSlot + "/" + sSub);
            }
            // part 23: four postfixes (ShouldKeepRemoteKingVisibleInRoom's Last) and the one transpiler on two targets, each install
            // deciding its own slot (13, 14; gap G3-P-4)
            foreach (var t in BranchPostfixTargets())
                sc.True(OwnersOn(t, "postfix").Contains(BranchOwner), "part 23's postfix on " + HookHub.TargetKey(t));
            sc.True(Harmony.GetPatchInfo(BranchPostfixTargets()[1])!.Postfixes.Single(x => x.owner == BranchOwner).priority == Priority.Last, "part 23's visibility postfix has Priority.Last (SRC CoopBranchVisibilityPatch.cs:127)");
            foreach (var t in BranchTranspilerTargets())
                sc.Seq(new[] { BranchOwner }, OwnersOn(t, "transpiler"), "part 23's transpiler on " + HookHub.TargetKey(t));
            sc.One(sc.Hub(), "^" + P(23) + " transpiler 13 on DeadCellsMultiplayerMod\\.ModEntry::ApplyRemoteDownedGhostPositions\\(NetNode\\): sites=1/1 ok$", "part 23's transpiler decides slot 13 in its install on ApplyRemoteDownedGhostPositions");
            sc.One(sc.Hub(), "^" + P(23) + " transpiler 14 on DeadCellsMultiplayerMod\\.ModEntry::FindNearestReviveTarget\\(\\): sites=1/1 ok$", "part 23's transpiler decides slot 14 in its install on FindNearestReviveTarget");
            sc.Equal(6, lines.Count(l => l.StartsWith("23\t", O) && l.Contains("\tinstalled\t", O)), "part 23's six installed records");
            sc.True(global::CoopBranchVisibilityPatch.Ready && !global::CoopBranchVisibilityPatch.Disabled && global::CoopBranchVisibilityPatch.InitializationError == null, "part 23 is ready: error " + (global::CoopBranchVisibilityPatch.InitializationError ?? "none"));
            // part 24: Part A and Part B's eight Harmony patches were made, then the native add accessor of Hook_Mob.onDirectHitFromHero
            // failed (offline, as part 21); its own catch undid them through HookHub.Unpatch
            var l24 = lines.Where(l => l.StartsWith("24\t", O)).ToList();
            sc.True(l24.Count == 8 && l24.All(l => !l.Contains("\tinstalled\t", O) && !l.Contains("\tnative\t", O)), "part 24: eight Harmony records, none left installed, no native record: " + string.Join(" | ", l24.Take(3)));
            sc.True((global::ComboFixPatch.InitializationError ?? "").StartsWith("Object reference not set to an instance of an object.", O) && !global::ComboFixPatch.Installed, "part 24 failed at its first native subscription: " + global::ComboFixPatch.InitializationError);
            sc.True(ComboTargets().All(t => !Patched(t, ComboOwner)) && !Patched(DiagFrameTarget(), ComboOwner) && !InventoryTargets().Any(t => Patched(t, ComboOwner)), "part 24 left no patch");
            // checklist K6 (FaultGate header) and gap G6-B7-3: each part's static gate holder is built inside its own module's call
            // (its first static field read is in Install), so TC_QA_FAULT=<Part>@gate:<owner> arms it (G10 qa-gate-* scenarios);
            // CoopBranchVisibilityMarker.Gate is first touched in a frame or patch callback (a recorded residual, not read here)
            // gap G6-B7-3 ("a G10 or bound check that the QA gate fault arms it"): with COOP_PROBE=1 and
            // TC_QA_FAULT=<Part>@gate:<owner> armed through the switch snapshot (FaultGate.ArmQa, as ModuleHost arms it), the real
            // gate's Ok() throws, and part 4's armed fault leaves part 24's gate alone; disarmed afterwards
            FaultGate? dialogGate = null;
            void GateOf(int row, Type t, string field, string owner, string policy)
            {
                var g = PartGate(t, field);
                sc.True(g != null && g.Module == row && g.Owner == owner && g.Policy.Name == policy,
                        "row " + row + "'s gate " + t.Name + "." + field + " (" + owner + ", " + policy + ") was built in its own module's call: module " + (g == null ? "none" : g.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (g == null)
                    return;
                if (row == 4)
                    dialogGate = g;
                var snap = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? Part(row) + "@gate:" + owner : null);
                bool armed = FaultGate.ArmQa(snap), threw = false, otherThrew = false;
                try
                {
                    try { g.Ok(); } catch (InvalidOperationException) { threw = true; }
                    if (row == 24 && dialogGate != null)
                        try { dialogGate.Ok(); } catch (InvalidOperationException) { otherThrew = true; }
                }
                finally
                {
                    FaultGate.ArmQa(null);
                }
                sc.True(armed && threw, "TC_QA_FAULT=" + Part(row) + "@gate:" + owner + " arms row " + row + "'s real gate (armed=" + armed + ")");
                if (row == 24)
                    sc.True(dialogGate != null && !otherThrew, "part 24's armed gate fault leaves part 4's gate alone");
            }
            GateOf(4, typeof(global::DialogPresencePatch), "Breaker", "DialogPresencePatch.Breaker", "Dialog");
            GateOf(21, typeof(global::BossOutroPatch), "Gate", "BossOutroPatch.Gate", "Standard");
            GateOf(22, typeof(global::CoopBossTargetPatch), "Gate", "CoopBossTargetPatch.Gate", "Standard");
            GateOf(23, typeof(global::CoopBranchVisibilityPatch), "VisibilityGate", "CoopBranchVisibilityPatch.VisibilityGate", "Standard");
            GateOf(23, typeof(global::CoopBranchVisibilityPatch), "HeadGate", "CoopBranchVisibilityPatch.HeadGate", "Standard");
            GateOf(24, typeof(global::ComboFixPatch), "Breaker", "ComboFixPatch.Breaker", "Standard");
            // gap G6-B7-1: every real reported transpiler's helpers column against the part methods its output calls
            var inv = InventoryTargets();
            var bt = BranchTranspilerTargets();
            CheckTranspilerHelpers(sc, new Dictionary<int, MethodBase>
            {
                [1] = DeadBaseMethod("EnsureViewportTracksHero"), [2] = inv[0], [3] = inv[1], [4] = inv[2], [5] = MobRegTarget(), [6] = RuneTarget(), [13] = bt[0], [14] = bt[1],
            });
        }

        /// <summary>M1 B7b: install-once's checks of the real parts 26, 27 and 29, of their FaultGate holders (checklist K6; gaps G2-B7-1
        /// and G2-P-7) and of part 27's data root (D-M1-16). Runs after the install, before the rollbacks.</summary>
        private static void B7bInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            // part 26: the two postfixes, UpdateLabels' with Priority.Last (SRC NameplatePatch.cs:108, 110)
            var np = NameplateTargets();
            foreach (var t in np)
                sc.Seq(new[] { NameplateOwner }, OwnersOn(t, "postfix"), "part 26's postfix on " + HookHub.TargetKey(t));
            sc.True(Harmony.GetPatchInfo(np[1])!.Postfixes.Single(x => x.owner == NameplateOwner).priority == Priority.Last, "part 26's UpdateLabels postfix has Priority.Last (SRC NameplatePatch.cs:110)");
            sc.Equal(2, lines.Count(l => l.StartsWith("26\t", O) && l.Contains("\tinstalled\t", O)), "part 26's two installed records");
            sc.True(global::NameplatePatch.Active && global::NameplatePatch.InitializationError == null, "part 26 is active: error " + (global::NameplatePatch.InitializationError ?? "none"));
            // part 29: the prefix on ShowReviveHintFor, the prefix and postfix on TryConsumeOneFlask, the postfix on ConsumeRemoteDownedStates
            var rc = ReviveCostTargets();
            sc.Seq(new[] { ReviveCostOwner }, OwnersOn(rc[0], "prefix"), "part 29's prefix on ModEntry.ShowReviveHintFor");
            sc.Seq(new[] { ReviveCostOwner }, OwnersOn(rc[1], "prefix"), "part 29's prefix on ModEntry.TryConsumeOneFlask");
            sc.Seq(new[] { ReviveCostOwner }, OwnersOn(rc[1], "postfix"), "part 29's postfix on ModEntry.TryConsumeOneFlask");
            sc.Seq(new[] { ReviveCostOwner }, OwnersOn(rc[2], "postfix"), "part 29's postfix on ModEntry.ConsumeRemoteDownedStates");
            sc.Equal(4, lines.Count(l => l.StartsWith("29\t", O) && l.Contains("\tinstalled\t", O)), "part 29's four installed records");
            var snap = global::CoopReviveCostPatch.Snapshot();
            sc.True(Equals(snap["published"], true) && Equals(snap["disabled"], false) && Equals(snap["tripped"], false) && snap["initializationError"] == null && Equals(snap["faults"], 0),
                    "part 29 is published, not disabled or tripped, no error, faults boxed as Int32 0: " + string.Join(",", snap.Where(kv => kv.Key != "latched").Select(kv => kv.Key + "=" + kv.Value)));
            // part 27: no Harmony; its first native subscription (Hook__Options.load) fails offline in the GameProxy add accessor, through
            // HookHub.AddEvent, after the hook's load gate was built; nothing was recorded
            var padError = global::PadFixStatus.InitError ?? "";
            sc.True(padError.Contains("NullReferenceException", O) && padError.Contains("at dc.Hook__Options.add_load(", O) && padError.Contains("at TwinCells.Platform.HookHub.AddEvent(", O),
                    "part 27 failed in the native add accessor of Hook__Options.load through HookHub.AddEvent: " + padError.Replace("\r", " ").Replace("\n", " "));
            sc.True(!global::PadFixStatus.Ready && !global::PadFixStatus.DpadHooked && global::PadFixStatus.ProxyCheck == "core" && global::PadFixStatus.NameGate == null && global::PadFixStatus.PadGate == null,
                    "part 27 is not ready, nothing hooked, ProxyCheck core (D-M1-12), the name and pad gates never built");
            sc.True(lines.All(l => !l.StartsWith("27\t", O)), "part 27 left no install record");
            // D-M1-16 (migration design 4.1 row B7 "offline test for the marker fallback"): TwinCells' data root holds no marker, the old
            // CoopPack folder beside it does, so part 27's context and state path are the old folder's; the old marker is only read
            var twin = System.IO.Path.Combine(PadDataDir, "TwinCells");
            var pack = System.IO.Path.Combine(PadDataDir, "CoopPack");
            sc.Equal(global::PadFixRules.StateFileName, ModuleContext.PadMarkerFile, "ModuleContext's marker file name is part 27's (PadFixRules.StateFileName)");
            sc.Equal(pack, global::CoopPadFix.Context?.DataRoot, "part 27's context passes the old CoopPack folder (D-M1-16)");
            sc.Equal(System.IO.Path.Combine(pack, global::PadFixRules.StateFileName), global::PadFixStatus.StatePath, "part 27's state path is the old marker (D-M1-16)");
            // M1 B8a (gap G7-B8-2 (a) of offline verification): what this proves offline is the root selection; part 27 fails at its
            // first native subscription before any marker read or write (PadFixOptionsPort.ReadMarker/WriteMarker never run here)
            sc.True(System.IO.File.ReadAllText(System.IO.Path.Combine(pack, "CoopPadFix.state")) == OldPadMarker && !System.IO.Directory.Exists(twin),
                    "offline nothing is written: the old marker file is byte for byte unchanged and TwinCells' data root was not created (part 27 fails before its marker port runs)");
            // checklist K6, gaps G2-B7-1 and G2-P-7: each holder is built in its own module's call and TC_QA_FAULT=<Part>@gate:<owner> arms it
            void GateOf(int row, Type t, string field, string owner, string policy)
            {
                var g = PartGate(t, field);
                sc.True(g != null && g.Module == row && g.Owner == owner && g.Policy.Name == policy,
                        "row " + row + "'s gate " + t.Name + "." + field + " (" + owner + ", " + policy + ") was built in its own module's call: module " + (g == null ? "none" : g.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (g == null)
                    return;
                var s = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? Part(row) + "@gate:" + owner : null);
                bool armed = FaultGate.ArmQa(s), threw = false;
                try { try { g.Ok(); } catch (InvalidOperationException) { threw = true; } }
                finally { FaultGate.ArmQa(null); }
                sc.True(armed && threw, "TC_QA_FAULT=" + Part(row) + "@gate:" + owner + " arms row " + row + "'s real gate (armed=" + armed + ")");
            }
            GateOf(26, typeof(global::NameplatePatch), "Gate", "NameplatePatch.Gate", "Standard");
            GateOf(27, typeof(global::PadFixStatus), "LoadGate", "load", "Standard");
            GateOf(29, typeof(global::CoopReviveCostPatch), "Breaker", "CoopReviveCostPatch.Breaker", "ReviveCost");
            // gap G2-B7-1: the product PadFixGate is the FaultGate subclass whose public volatile bool field Tripped the pad probe reads
            // (CoopPadFixProbe.cs:126-141: Faults by GetProperty, Tripped by GetField), set exactly at the trip; its counting is SRC's
            // (PadFixRules.cs:280-287: Fail() true exactly once, 8 consecutive or 64 in total; the old gate checks of G9 rules.PadRules)
            var tf = typeof(global::PadFixGate).GetField("Tripped", BindingFlags.Public | BindingFlags.Instance);
            sc.True(typeof(FaultGate).IsAssignableFrom(typeof(global::PadFixGate)) && typeof(global::PadFixGate).IsSealed && tf != null && tf.FieldType == typeof(bool) &&
                    tf.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsVolatile)) && typeof(global::PadFixGate).GetProperty("Faults")?.PropertyType == typeof(long),
                    "PadFixGate is a sealed FaultGate with a public volatile bool field Tripped and the property Faults (the probe's reads)");
            var pg = new global::PadFixGate("g10");
            var edges = Enumerable.Range(1, 9).Select(_ => pg.FaultEdge()).ToList();
            sc.True(pg.Owner == "g10" && pg.Policy.Name == "Standard" && edges.Count(e => e) == 1 && edges[7] && pg.Tripped && ((FaultGate)pg).Tripped && pg.Faults == 9,
                    "8 consecutive faults: FaultEdge true once, at the 8th; the field Tripped follows; 9 faults counted");
            var pt = new global::PadFixGate("g10-total");
            for (int round = 0; round < 9; round++) { for (int i = 0; i < 7; i++) pt.FaultEdge(); pt.Ok(); }
            bool open = !pt.Tripped && pt.Faults == 63;
            sc.True(open && pt.FaultEdge() && pt.Tripped, "63 faults with Ok between keep it open; the 64th total trips it and sets the field");
        }

        // M1 B8a: the code table also builds rows 7 Frame and 10 Lobby (notBuilt=7). Part 7 installs its callback finalization (a prefix
        // (First) on the pinned HashlinkSharp HlCallback.get_NativePointer and a postfix (Last) on the DCCM-internal HookOrigClosure
        // constructor; its HashlinkSharp.dll check passes on RefDir's pinned file through EnvironmentPins.FileMatches), its hot paths (two
        // prefixes on MobsSynchronization) and its position gate (a postfix and a prefix); its player colours subscribe Hook_Boot.render,
        // whose GameProxy add accessor needs the HashLink VM offline (as part 14's), so PlayerTint alone fails and the entry logs and
        // swallows it, as in Alpha2. Part 10's entry installs its sub-parts in order, each in its own try/catch: LobbyUi fails closed
        // offline at its render hook (the same add accessor) after its own Harmony patches, which its Rollback undoes through
        // HookHub.Unpatch; REFRESH (LobbyRefresh.Boot, the explicit step before CAP) and CAP install; COLOR refuses without
        // COOP_SYNC_DISABLE_COLORS=1 before any patch. Part 10's five gates are built in row 10's call with the reviewed Sink (gap G2-B8-1).
        // install-once-switch switches part 7 off by its canonical switch and part 10 by its alias.
        // M2 B11 GC2: part 7 also installs its GC root tail repair, a DCCM IOnNativeEvent receiver (Priority -9998, right after
        // HashlinkObjManager's SearchRoots; its HashlinkSharp.dll check is the same EnvironmentPins.FileMatches as the callback
        // finalization's). It patches nothing, so part 7 keeps four Harmony records (M2 B11 GC's prefix on Native.GcScanManagedRef was
        // never called: the JIT inlines that method into DCCM's native GC hook).
        private const string CallbackOwner = "CoopFrameFix.CallbackFinalization.20261110";
        private const string BossPartOwner = "CoopFrameFix.HotPaths.20261110.BossPart";
        private const string AffectOwner = "CoopFrameFix.HotPaths.20261110.Affect";
        private const string PosGateOwner = "CoopFrameFix.PositionGate.20261110";
        private const string LobbyUiOwner = "CoopLobby.Ui.20261110";
        private const string LobbyCapOwner = "CoopLobby.Cap.20261110";
        private const string LobbyColorOwner = "CoopLobby.Color.20261110";
        private const string LobbyRefreshOwner = "CoopLobby.Refresh.20261112";

        private static readonly string[] FrameOwners = { CallbackOwner, BossPartOwner, AffectOwner, PosGateOwner };
        private static readonly string[] LobbyOwners = { LobbyUiOwner, LobbyCapOwner, LobbyColorOwner, LobbyRefreshOwner };

        private static MethodBase[] FrameHotTargets() => new[] { LegacyMethod(MsType, "IsBossOwnedTransientPart"), LegacyMethod(MsType, "BuildMobAffectPresencePayload") };

        private static MethodBase[] FramePosTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "ResetLocalHeroPositionSendCache"), LegacyMethod("NetNode", "TickSend") };

        private static MethodBase[] LobbyRefreshTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.LobbySession", "RefreshRoomStatusMenuIfVisible"), LegacyMethod("DeadCellsMultiplayerMod.LobbySession", "ShowHostStatusMenu"), LegacyMethod("DeadCellsMultiplayerMod.LobbySession", "ShowClientWaitingMenu") };

        private static MethodBase[] LobbyCapTargets() => new[] { LegacyMethod("NetNode", "SendLineToClientSafe"), LegacyMethod("NetNode", "TryGetOrRegisterSteamClient"), LegacyMethod("NetNode", "HandleLine"), LegacyMethod("NetNode", "CompleteHostHandshake"), LegacyMethod("DeadCellsMultiplayerMod.LobbySession", "NotifyProtocolMismatch") };

        /// <summary>M1 B8a (gap G7-B8-1 of offline verification): one install-once check group; an exception it throws is a
        /// failure of that group, never a skip of the rollbacks that follow.</summary>
        private static void Guarded(Sc sc, string what, Action<Sc> check)
        {
            try { check(sc); }
            catch (Exception e) { sc.True(false, what + " threw " + e.GetType().Name + ": " + e.Message); }
        }

        /// <summary>M1 B8a: install-once's checks of the real parts 7 and 10 and of part 10's five FaultGate holders (checklist K6; the
        /// reviewed Sink, gap G2-B8-1). Runs after the install, before the rollbacks.</summary>
        private static void B8aInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            // part 7: callback finalization (SRC CallbackFinalization.cs:101-102), hot paths (HotPaths.cs:87, 115), position gate
            // (PositionGate.cs:69-70); player colours failed at the GameProxy add accessor of Hook_Boot.render, through HookHub.AddEvent
            var getter = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "HashlinkSharp").GetType("Hashlink.Wrapper.Callbacks.HlCallback", true)!.GetProperty("NativePointer")!.GetGetMethod()!;
            var closure = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "ModCore").GetType("ModCore.Hooks.HookOrigClosure", true)!.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Single();
            sc.Seq(new[] { CallbackOwner }, OwnersOn(getter, "prefix"), "part 7's prefix on HlCallback.get_NativePointer");
            sc.True(Harmony.GetPatchInfo(getter)?.Prefixes.FirstOrDefault(x => x.owner == CallbackOwner)?.priority == Priority.First, "part 7's NativePointer prefix has Priority.First (SRC CallbackFinalization.cs:101)");
            sc.Seq(new[] { CallbackOwner }, OwnersOn(closure, "postfix"), "part 7's postfix on the DCCM-internal HookOrigClosure constructor");
            sc.True(Harmony.GetPatchInfo(closure)?.Postfixes.FirstOrDefault(x => x.owner == CallbackOwner)?.priority == Priority.Last, "part 7's HookOrigClosure postfix has Priority.Last (SRC CallbackFinalization.cs:102)");
            var hot = FrameHotTargets();
            sc.Seq(new[] { BossPartOwner }, OwnersOn(hot[0], "prefix"), "part 7's prefix on MobsSynchronization.IsBossOwnedTransientPart");
            sc.Seq(new[] { AffectOwner }, OwnersOn(hot[1], "prefix"), "part 7's prefix on MobsSynchronization.BuildMobAffectPresencePayload");
            var pos = FramePosTargets();
            sc.True(!OwnersOn(pos[0], "postfix").Contains(PosGateOwner), "forced sends are invalidated directly");
            sc.True(!OwnersOn(pos[1], "prefix").Contains(PosGateOwner), "position admission runs once in TickSend");
            // M2 B11 GC2: the GC root tail receiver (no Harmony record; registered in ModCore's EventSystem)
            sc.True(global::GcRootTail.Ready && !global::GcRootTail.Disabled && global::GcRootTail.InitializationError == null, "part 7's GC root tail repair is ready: error " + (global::GcRootTail.InitializationError ?? "none"));
            sc.True(ModCore.Events.EventSystem.FindReceivers<ModCore.Events.Interfaces.IOnNativeEvent>().Count(r => r.GetType().DeclaringType == typeof(global::GcRootTail) && ((ModCore.Events.IEventReceiver)r).Priority == -9998) == 1, "part 7's GC root tail receiver is registered once with Priority -9998");
            sc.Equal(4, lines.Count(l => l.StartsWith("07\t", O) && l.Contains("\tinstalled\t", O)), "part 7's four installed records");
            sc.True(lines.All(l => !l.StartsWith("07\t", O) || !l.Contains("\tnative\t", O)), "part 7 holds no native record (the render subscription failed before it was made)");
            sc.True(global::CallbackFinalization.Ready && !global::CallbackFinalization.Disabled && global::CallbackFinalization.InitializationError == null, "part 7's callback finalization is ready (its HashlinkSharp.dll check passed): error " + (global::CallbackFinalization.InitializationError ?? "none"));
            sc.True(global::HotPaths.BossPartReady && global::HotPaths.AffectReady && global::HotPaths.BossPartError == null && global::HotPaths.AffectError == null, "part 7's two hot paths are ready");
            sc.True(global::PositionGate.Ready && !global::PositionGate.Disabled && global::PositionGate.InitializationError == null, "part 7's position gate is ready");
            var tintError = global::PlayerTint.InitializationError ?? "";
            sc.True(global::PlayerTint.Current == global::PlayerTint.Mode.Failed && tintError.StartsWith("Object reference not set to an instance of an object.", O),
                    "part 7's player colours failed at the native Hook_Boot.render subscription (offline, no HashLink VM): " + global::PlayerTint.Current + " " + tintError);
            // part 10: REFRESH's prefix and two postfixes (registered after LobbyUi's, SRC LobbyRefresh.cs:87-89) and CAP's five First
            // prefixes, two with before = CSF and the colour owner, and its Normal frame postfix (SRC LobbyCap.cs:176-184)
            var rf = LobbyRefreshTargets();
            sc.Seq(new[] { LobbyRefreshOwner }, OwnersOn(rf[0], "prefix"), "part 10's REFRESH prefix on LobbySession.RefreshRoomStatusMenuIfVisible");
            sc.True(OwnersOn(rf[1], "postfix").Contains(LobbyRefreshOwner) && OwnersOn(rf[2], "postfix").Contains(LobbyRefreshOwner), "part 10's REFRESH postfixes on ShowHostStatusMenu and ShowClientWaitingMenu");
            var cap = LobbyCapTargets();
            foreach (var t in cap)
                sc.True(Harmony.GetPatchInfo(t)?.Prefixes.Count(x => x.owner == LobbyCapOwner && x.priority == Priority.First) == 1, "part 10's CAP prefix (First) on " + HookHub.TargetKey(t));
            foreach (var i in new[] { 0, 2 })
                sc.Seq(new[] { "local.deadcells.syncfixes.1", LobbyColorOwner }, Harmony.GetPatchInfo(cap[i])?.Prefixes.FirstOrDefault(x => x.owner == LobbyCapOwner)?.before?.ToList() ?? new List<string>(),
                       "part 10's CAP prefix on " + cap[i].Name + " sorts before CoopSyncFixes and the colour owner (SRC LobbyCap.cs:178, 180)");
            sc.True(Harmony.GetPatchInfo(DiagFrameTarget())?.Postfixes.Count(x => x.owner == LobbyCapOwner && x.priority == Priority.Normal) == 1, "part 10's CAP postfix (Normal) on ModEntry.OnFrameUpdate");
            sc.Equal(9, lines.Count(l => l.StartsWith("10\t", O) && l.Contains("\tinstalled\t", O)), "part 10's nine installed records (REFRESH 3, CAP 6)");
            sc.True(!OwnerPatched(LobbyUiOwner) && !OwnerPatched(LobbyColorOwner), "part 10's UI (rolled back by itself at its render hook) and COLOR (refused before any patch) left no patch");
            sc.True(lines.All(l => !l.StartsWith("10\t", O) || !l.Contains("\tnative\t", O) || !l.Contains("\tinstalled\t", O)), "part 10 holds no installed native record");
            sc.True(global::LobbyCap.Notice == null && global::LobbyColorState.PartRunning == false, "part 10's CAP has no notice yet and COLOR is not running");
            // checklist K6 and gap G2-B8-1: each of part 10's five gates is built in row 10's call with FaultPolicies.Standard and the
            // reviewed Sink LobbyCore.GateSink, and TC_QA_FAULT=CoopLobby@gate:<name> arms it
            void GateOf(Type t, string field, string owner)
            {
                var g = PartGate(t, field);
                sc.True(g != null && g.Module == 10 && g.Owner == owner && g.Policy.Name == "Standard" && ReferenceEquals(g.Sink, global::LobbyCore.GateSink),
                        "row 10's gate " + t.Name + "." + field + " (" + owner + ", Standard, Sink LobbyCore.GateSink) was built in its own module's call: module " + (g == null ? "none" : g.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (g == null)
                    return;
                var s = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? Part(10) + "@gate:" + owner : null);
                bool armed = FaultGate.ArmQa(s), threw = false;
                try { try { g.Ok(); } catch (InvalidOperationException) { threw = true; } }
                finally { FaultGate.ArmQa(null); }
                sc.True(armed && threw, "TC_QA_FAULT=" + Part(10) + "@gate:" + owner + " arms row 10's real gate (armed=" + armed + ")");
            }
            GateOf(typeof(global::LobbyUi), "Gate", "LobbyUi");
            GateOf(typeof(global::LobbyUiPages), "Gate", "LobbyUi.Pages");
            GateOf(typeof(global::LobbyCap), "Gate", "LobbyCap");
            GateOf(typeof(global::LobbyColor), "Faults", "LobbyColor");
            GateOf(typeof(global::LobbyRefresh), "Gate", "LobbyRefresh");
            // the reviewed Sink writes SRC's text (src/Platform/FaultGate.cs Fail(Exception), SRC LobbyCore.cs:66-72) for a test gate
            var said = new List<string>();
            var tg = new FaultGate("LobbyG10", FaultPolicies.Standard) { Sink = said.Add };
            tg.Fail(new InvalidOperationException("x"));
            sc.Seq(new[] { "LobbyG10 fault: x" }, said, "Fail(Exception) gives the sink SRC's first-fault text");
            // M1 B10b (D-M1-17): the two transitional lookups of B8a are deleted; parts 7 and 10 read CoopSyncFixes typed: the FIND form
            // Present(SyncFixes) ? typeof(CoopSyncFixes) : null (R4, R5) gives null here, as PackParts.FindType did (row 19 failed offline),
            // and part 7 is Present; part 10's LookUpCsf (X4) names typeof(CoopSyncFixes) whatever CSF's state, as Alpha2's AppDomain scan did
            const BindingFlags HostMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            sc.True(typeof(ModuleHost).GetMethods(HostMembers).All(x => x.Name != "TypeIfPresent" && x.Name != "TypeAnyState"),
                    "ModuleHost has no TypeIfPresent and no TypeAnyState any more (M1 B10b, D-M1-17)");
            sc.True(!ModuleHost.Present(ModuleId.SyncFixes) && ModuleHost.StateOf(ModuleId.SyncFixes) == ModuleState.Failed && ModuleHost.Present(ModuleId.Frame),
                    "Present(SyncFixes) is false (row 19 built, failed offline), so the typed FIND form of parts 7 and 10 finds no CoopSyncFixes; part 7 is Present");
        }

        // M1 B8b: the code table also builds rows 28 PartyHud and 30 TransitionGate (notBuilt=5). Part 28 installs its five Harmony patches
        // (postfixes on MultiplayerUI.initkingLife and UpdateLifeBar, the prefix on UpdateSlotLabel, its wire's First prefix on
        // NetNode.HandleLine and the frame postfix; SRC CoopPartyHudPatch.cs:145-149). Part 30 installs its wire's First prefix on HandleLine
        // and its frame postfix, then subscribes the native Hook_PerkMaster.setDoor handler, whose GameProxy add accessor needs the HashLink
        // VM offline (as part 14's), so its own catch undoes the two patches through HookHub.Unpatch and the module fails closed (2/2 steps).
        // Both gates are built in their own module's call. install-once-switch switches part 28 off by its canonical switch and part 30 by
        // its alias.
        private const string PartyHudOwner = "CoopPartyHud.Panel.20261112";
        private const string TransitionGateOwner = "CoopTransitionGate.Doors.20261112";

        private static MethodBase[] PartyHudUiTargets() => new[] { LegacyMethod("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", "initkingLife"), LegacyMethod("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", "UpdateSlotLabel"), LegacyMethod("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", "UpdateLifeBar") };

        /// <summary>M1 B8b: install-once's checks of the real parts 28 and 30 and of their FaultGate holders (checklist K6). Runs after the
        /// install, before the rollbacks.</summary>
        private static void B8bInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            // part 28: the three MultiplayerUI patches, the wire prefix (First) and the frame postfix (SRC CoopPartyHudPatch.cs:145-149)
            var ui = PartyHudUiTargets();
            sc.Seq(new[] { PartyHudOwner }, OwnersOn(ui[0], "postfix"), "part 28's postfix on MultiplayerUI.initkingLife");
            sc.Seq(new[] { PartyHudOwner }, OwnersOn(ui[1], "prefix"), "part 28's prefix on MultiplayerUI.UpdateSlotLabel");
            sc.Seq(new[] { PartyHudOwner }, OwnersOn(ui[2], "postfix"), "part 28's postfix on MultiplayerUI.UpdateLifeBar");
            sc.True(Harmony.GetPatchInfo(LegacyMethod("NetNode", "HandleLine"))?.Prefixes.Count(x => x.owner == PartyHudOwner && x.priority == Priority.First) == 1, "part 28's wire prefix (First) on NetNode.HandleLine");
            sc.True(Harmony.GetPatchInfo(DiagFrameTarget())?.Postfixes.Count(x => x.owner == PartyHudOwner && x.priority == Priority.Normal) == 1, "part 28's frame postfix (Normal) on ModEntry.OnFrameUpdate");
            sc.True(!Patched(LegacyMethod("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", "DrawPartyChip"), PartyHudOwner) && !Patched(LegacyMethod("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI", "KingLifeUpdate"), PartyHudOwner),
                    "part 28 leaves DrawPartyChip and KingLifeUpdate unpatched (relied on: build/legacy-pins.tsv rows)");
            sc.Equal(5, lines.Count(l => l.StartsWith("28\t", O) && l.Contains("\tinstalled\t", O)), "part 28's five installed records");
            sc.True(global::CoopPartyHudPatch.Ready && global::CoopPartyHudPatch.Running && !global::CoopPartyHudPatch.Disabled && global::CoopPartyHudPatch.InitializationError == null,
                    "part 28 is ready and running: error " + (global::CoopPartyHudPatch.InitializationError ?? "none"));
            // part 30: its install failed closed at the native setDoor subscription and undid its two Harmony patches itself. SRC keeps
            // error.Message (CoopTransitionGatePatch.cs:100), here the TargetInvocationException of the add accessor that
            // EventInfo.AddEventHandler invoked inside HookHub.AddEvent; the module line above carries the innermost message
            var gateError = global::CoopTransitionGatePatch.InitializationError ?? "";
            sc.True(!global::CoopTransitionGatePatch.Ready && gateError == "Exception has been thrown by the target of an invocation.",
                    "part 30 failed at the native Hook_PerkMaster.setDoor subscription (offline, no HashLink VM; SRC's error.Message of the reflective add): " + gateError);
            sc.True(!OwnerPatched(TransitionGateOwner), "part 30 left no patch (its own catch undid both through HookHub.Unpatch)");
            sc.True(lines.All(l => !l.StartsWith("30\t", O) || !l.Contains("\tinstalled\t", O)), "part 30 holds no installed record");
            // checklist K6: each part's gate is built in its own module's call, with its policy, and TC_QA_FAULT=<Part>@gate:<name> arms it
            void GateOf(int row, FaultGate? g, string owner, string policy)
            {
                sc.True(g != null && g.Module == row && g.Owner == owner && g.Policy.Name == policy,
                        "row " + row + "'s gate " + owner + " (" + policy + ") was built in its own module's call: module " + (g == null ? "none" : g.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (g == null)
                    return;
                var s = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? Part(row) + "@gate:" + owner : null);
                bool armed = FaultGate.ArmQa(s), threw = false;
                try { try { g.Ok(); } catch (InvalidOperationException) { threw = true; } }
                finally { FaultGate.ArmQa(null); }
                sc.True(armed && threw, "TC_QA_FAULT=" + Part(row) + "@gate:" + owner + " arms row " + row + "'s real gate (armed=" + armed + ")");
            }
            GateOf(28, PartGate(typeof(global::CoopPartyHudPatch), "Gate"), "CoopPartyHudPatch.Gate", "PartyHud");
            GateOf(30, PartGate(typeof(global::CoopTransitionGatePatch), "Gate"), "CoopTransitionGatePatch.Gate", "Standard");
        }

        // M1 B9a: the code table also builds rows 16 ShrineDeath (the game-init row) and 17 Shrine (notBuilt=3). CoopSyncFixes (row 19)
        // is not built before B10, so both fail closed, as an Alpha2 install without CoopSyncFixes did: part 17 at its CoopSyncFixes check
        // (CoopSyncFixes not Present: "CoopShrineFix requires reviewed CoopSyncFixes FFF00CA3", SRC ShrineReplicaPatch.cs:96) before
        // its Harmony instance, a patch or a hook; part 16, deferred at Install, at game init at its first companion check (part 17 is not
        // Present: "Exact companion required: ShrineReplicaPatch", SRC ShrineLateDeathPatch.cs:87, 103) before any patch or hook. So part
        // 16's transpiler on CoopSyncFixes' output (build/transpilers.tsv slot 7) makes no decision before B10 (migration design 4.1 row B9:
        // "until then part 16 fails closed as CSF absent"). Neither part has a FaultGate. install-once-switch switches part 16 off by its
        // canonical switch and part 17 by its alias.
        // M1 B10a: row 19 is built now: part 17 passes its CoopSyncFixes check and fails offline at its native subscription, so part 16 fails at
        // the CoopSyncFixes-absent CHAIN (part 17 fails at its CSF check, so part 16 fails at its part-17 companion check); part 16's own
        // CSF check ("Exact companion required: CoopSyncFixes", reached only with part 17 present) is asserted by G9 bound.ShrineDeath
        // mode csf-absent (a stand-in part 17), a required B9 gate; G10 has no stand-in rows (deviation recorded in engineering review).
        private const string ShrineDeathOwner = "CoopShrineDeathFix.ExactNativeRetirement.20261108";
        private const string ShrineOwner = "CoopShrineFix.NativeSourcePair.20261108";

        private static MethodBase[] ShrineTargets() => new[] { LegacyMethod(MsType, "ConsumeIncomingMobRegistry"), LegacyMethod(MsType, "ResolveTrackedMobForIncomingStateLocked"), LegacyMethod(MsType, "TryCaptureClientTombstoneForMappedMobLocked"), LegacyMethod(MsType, "ResetMobTrackingStateLocked") };

        private static MethodBase[] ShrineDeathTargets() => new[] { LegacyMethod(MsType, "FlushPendingClientAuthoritativeDeaths"), LegacyMethod(MsType, "RunAuthoritativeClientDeathNow"), LegacyMethod(MsType, "ResetMobTrackingStateLocked"),
                                                                    LegacyMethod(MsType, "Hook_Mob_onDie"), typeof(global::ShrineReplicaPatch).GetMethods(AnyDeclared).Single(x => x.Name == "RememberReplica") };

        // M1 B9b: the code table also builds row 25 DeathSound (notBuilt=2). Offline it fails closed at its first native subscription (the
        // GameProxy add accessor of Hook_Mob.playDamageSounds needs the HashLink VM, as part 14's), after Bind and its three Harmony
        // patches; its own catch undid them through HookHub.Unpatch (SRC DeathSoundPatch.cs:137-142). Bind ran fully before: the 0Harmony
        // check on RefDir's pinned file, CoopSyncFixes absent (not Present: SnapshotFenceBound false), part 16 Present (Deferred at
        // that moment, as in Alpha2: ShrineReceiptsBound true) and ProxyFingerprint core (D-M1-12). Its FaultGate is built in its own
        // module's call (checklist K6). install-once-switch switches it off by its alias.
        private const string DeathSoundOwner = "CoopDeathSoundFix.NetworkDeathSound.20261112";

        private static MethodBase[] DeathSoundTargets() => new[] { LegacyMethod(MsType, "RunWithAuthoritativeClientMobDie"), LegacyMethod(MsType, "Hook_Mob_onDie") };

        /// <summary>M1 B9b: install-once's checks of the real part 25 and its FaultGate holder (checklist K6). Runs after the install,
        /// before the rollbacks.</summary>
        private static void B9bInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            var l25 = lines.Where(l => l.StartsWith("25\t", O)).ToList();
            sc.True(l25.Count == 3 && l25.All(l => !l.Contains("\tinstalled\t", O) && !l.Contains("\tnative\t", O)), "part 25: three Harmony records (the prefix and finalizer on RunWithAuthoritativeClientMobDie, the prefix on Hook_Mob_onDie), none left installed, no native record: " + string.Join(" | ", l25));
            var e25 = global::DeathSoundPatch.InitializationError ?? "";
            sc.True(!global::DeathSoundPatch.ReadyToRun && !global::DeathSoundPatch.Disabled && e25.StartsWith("Object reference not set to an instance of an object.", O),
                    "part 25 failed at its first native subscription (Hook_Mob.playDamageSounds, offline: no HashLink VM): " + e25);
            sc.True(!OwnerPatched(DeathSoundOwner) && DeathSoundTargets().All(t => !Patched(t, DeathSoundOwner)), "part 25 left no patch (its own catch undid its three patches through HookHub.Unpatch)");
            // Bind's results (SRC DeathSoundPatch.cs:186-210): X1 with ModuleHost's presence; D-M1-12
            sc.True(!global::DeathSoundPatch.SnapshotFenceBound, "part 25 found no CoopSyncFixes (Present(SyncFixes) is false: M1 B10a, row 19 failed offline before row 25's install; M1 B10b: the typed FIND form, X1): snapshotFence=False");
            sc.True(global::DeathSoundPatch.ShrineReceiptsBound, "part 25 bound part 16's receipts: row 16 was Present (Deferred) at row 25's install, as in Alpha2 (shrineReceipts=True)");
            sc.Equal("core", global::DeathSoundPatch.ProxyFingerprint, "part 25's proxy= field prints core (D-M1-12)");
            // checklist K6: the gate is built in row 25's own call, with its policy, and TC_QA_FAULT=CoopDeathSoundFix@gate:<name> arms it
            var g = PartGate(typeof(global::DeathSoundPatch), "FaultState");
            sc.True(g != null && g.Module == 25 && g.Owner == "DeathSoundPatch.FaultState" && g.Policy.Name == "Standard",
                    "row 25's gate DeathSoundPatch.FaultState (Standard) was built in its own module's call: module " + (g == null ? "none" : g.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (g != null)
            {
                var s = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? Part(25) + "@gate:DeathSoundPatch.FaultState" : null);
                bool armed = FaultGate.ArmQa(s), threw = false;
                try { try { g.Ok(); } catch (InvalidOperationException) { threw = true; } }
                finally { FaultGate.ArmQa(null); }
                sc.True(armed && threw, "TC_QA_FAULT=" + Part(25) + "@gate:DeathSoundPatch.FaultState arms row 25's real gate (armed=" + armed + ")");
            }
        }

        // M1 B11-pre: the code table also builds row 20 Opt (M1 B11a: after row 19, notBuilt=0). Initialize installs
        // OptClient (prefix Last + finalizer on MobsSynchronization.Hook_Mob_preUpdate) and OptMinimap (prefix First on ModEntry.Hook_MiniMap_track,
        // prefix Last on Minimapreveal.Hook_MiniMap_postUpdate); OptHost only binds (its IL reads go through IlBytes on the file-loaded
        // TwinCells.dll and GameProxy.dll, gap G2-B11-4) and registers its own DCCM IOnGameEndInit receiver. Its T1 depends on CoopSyncFixes:
        // offline row 19 fails at its first native subscription before row 20 installs, so CoopSyncFixes is not Present and the typed R11
        // lookup (M1 B11a: Present(SyncFixes) ? typeof(CoopSyncFixes) : null) is null: T1 fails closed ("not installed:
        // CoopSyncFixes is not loaded", SRC OptHost.cs:297; T1 with CSF present: scenario opt-csf-present and bound.OptGuard mode guard).
        // B11preInstalled then delivers the end-init event to that receiver, as DCCM does:
        // the late installs (migration design 1.3) of A1, A3 and the T2/T3 transpiler are journaled late, the transpiler decides found 2 (slot 12,
        // port review 3.1) and its output calls exactly its two helpers. The seven gates are built in module 20's call (checklist K6:
        // OptClient's and OptMinimap's gate, and since M1 B12a, gap G11-B12-1, OptHost's five HostItem gates).
        private const string OptHostOwner = "CoopOpt.Host.20261111";
        private const string OptClientOwner = "CoopOpt.Client.20261111";
        private const string OptMinimapOwner = "CoopOpt.Minimap.20261111";
        private static readonly string[] OptOwners = { OptHostOwner, OptClientOwner, OptMinimapOwner };

        /// <summary>M1 B11-pre: install-once's checks of the real part 20, its end-init late install and its gates. Runs after the install,
        /// before the rollbacks.</summary>
        private static void B11preInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            const BindingFlags SF = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            var host = typeof(global::OptHost);
            object Item(string id) => host.GetField(id, SF)!.GetValue(null)!;
            bool Installed(object it) => (bool)it.GetType().GetField("Installed")!.GetValue(it)!;
            string Reason(object it) => (string)it.GetType().GetField("Reason")!.GetValue(it)!;
            int StateOf(object it) => (int)it.GetType().GetField("State")!.GetValue(it)!;
            int GuardSize(string field) { var g = host.GetField(field, SF)!.GetValue(null); return g == null ? -1 : ((Array)g.GetType().GetField("Methods")!.GetValue(g)!).Length; }
            // OptClient and OptMinimap: their patches, owners and priorities (SRC OptClient.cs:109, OptMinimap.cs:130-132)
            var preUpdate = LegacyMethod(MsType, "Hook_Mob_preUpdate");
            var track = LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "Hook_MiniMap_track");
            var postUpdate = LegacyMethod("DeadCellsMultiplayerMod.MultiplayerModUI.Minimap.Minimapreveal", "Hook_MiniMap_postUpdate");
            sc.Seq(new[] { OptClientOwner }, OwnersOn(preUpdate, "prefix"), "OptClient's prefix on MobsSynchronization.Hook_Mob_preUpdate");
            sc.Seq(new[] { OptClientOwner }, OwnersOn(preUpdate, "finalizer"), "OptClient's finalizer on MobsSynchronization.Hook_Mob_preUpdate");
            sc.True(Harmony.GetPatchInfo(preUpdate)!.Prefixes.Single().priority == Priority.Last, "OptClient's prefix has Priority.Last");
            sc.True(global::OptClient.FastPathOn, "OptClient's fast path is on after its install (its guard found only allowed patches)");
            sc.Seq(new[] { OptMinimapOwner }, OwnersOn(track, "prefix"), "OptMinimap's prefix on ModEntry.Hook_MiniMap_track");
            sc.True(Harmony.GetPatchInfo(track)!.Prefixes.Single().priority == Priority.First, "OptMinimap's track prefix has Priority.First");
            sc.Seq(new[] { OptMinimapOwner }, OwnersOn(postUpdate, "prefix"), "OptMinimap's prefix on Minimapreveal.Hook_MiniMap_postUpdate");
            sc.True(Harmony.GetPatchInfo(postUpdate)!.Prefixes.Single().priority == Priority.Last, "OptMinimap's postUpdate prefix has Priority.Last");
            // OptHost bound at Initialize; T1 fails closed while CoopSyncFixes is not Present (the typed R11 lookup, M1 B11a)
            sc.True(ModuleHost.StateOf(ModuleId.SyncFixes) == ModuleState.Failed && !ModuleHost.Present(ModuleId.SyncFixes), "CoopSyncFixes is not Present at row 20's install (row 19 failed offline before it): the typed R11 lookup finds nothing");
            sc.True((bool)host.GetField("_bound", SF)!.GetValue(null)!, "OptHost bound at Initialize");
            var t1 = Item("T1");
            sc.True(!Installed(t1) && Reason(t1) == "not installed: CoopSyncFixes is not loaded", "T1 fails closed without CoopSyncFixes (SRC's text): " + Reason(t1));
            foreach (var id in new[] { "A1", "A3", "T2", "T3" })
                sc.True(Installed(Item(id)), "host " + id + " bound offline (its IL reads through IlBytes on the file-loaded TwinCells.dll and GameProxy.dll): " + Reason(Item(id)));
            // the guard closures on TwinCells.dll (port review risk 15: <= R.MaxGuarded 4096)
            foreach (var g in new[] { "A1Guard", "A3Guard", "T2Chain", "T3Proxy" })
            {
                int n = GuardSize(g);
                sc.True(n > 0 && n <= 4096, "host guard " + g + " has " + n + " methods (0 < n <= 4096)");
            }
            // M1 B11b (gap G2-B11-3): CoopOpt.Initialize drops IlBytes' cached module images once the sub-parts' install-time IL reads
            // (the guard walks, ProxyGetter) are done (CoopOpt.cs:29), so no file image stays mapped (test-side reflection on the cache)
            var images = (System.Collections.ICollection)typeof(IlBytes).GetField("Images", SF)!.GetValue(null)!;
            sc.Equal(0, images.Count, "IlBytes holds no module image after row 20's Initialize (CoopOpt's IlBytes.Clear after the installs, gap G2-B11-3)");
            // M1 B11b (gap G2-B11-4, its offline half): every method the guard walks reached (each one's IL was read through IlBytes, or
            // is a guarded member of a framework assembly) lives in a module loaded from a file, the only kind IlBytes reads
            var walked = new[] { "A1Guard", "A3Guard", "T2Chain", "T3Proxy" }.Select(f => host.GetField(f, SF)!.GetValue(null)).Where(g => g != null)
                                                                            .SelectMany(g => (MethodBase[])g!.GetType().GetField("Methods")!.GetValue(g)!).ToList();
            var modules = walked.Select(m => m.Module).Distinct().ToList();
            sc.True(walked.Count > 0 && modules.All(m => !m.Assembly.IsDynamic && !string.IsNullOrEmpty(m.Assembly.Location) && System.IO.File.Exists(m.FullyQualifiedName)),
                    "every guarded method's module is loaded from a file (offline: " + string.Join(", ", modules.Select(m => m.Name).OrderBy(x => x, StringComparer.Ordinal)) + ")");
            // nothing of OptHost is patched before end-init
            var hostTargets = new[] { "IsMobHostileToPlayers", "IsSyncMob", "IsMobNearAnyRemotePlayer", "TryActivateHostMobForRemotePlayer", "IsAcquirablePlayerCombatTargetForMob" }.Select(x => LegacyMethod(MsType, x)).ToList();
            var identity = LegacyMethod(MsType, "IsEntityOnCurrentCombatIdentity");
            sc.True(!OwnerPatched(OptHostOwner), "OptHost patched nothing at Initialize");
            // the end-init event, as DCCM delivers it to OptHost's own receiver (SRC OptHost.cs:149, 158-163). M1 B11 fixes round 1:
            // through DCCM's EventSystem (the receiver registered once, then BroadcastEvent<IOnGameEndInit>), not a direct call
            BroadcastOptEndInit(sc);
            foreach (var id in new[] { "A1", "A3", "T2", "T3" })
                sc.True(Installed(Item(id)) && StateOf(Item(id)) == 0, "host " + id + " installed at end-init, waiting to arm: " + Reason(Item(id)));
            sc.True(StateOf(t1) == 2 && !Installed(t1), "T1 stays off");
            sc.Seq(new[] { OptHostOwner }, OwnersOn(hostTargets[0], "prefix"), "A1's prefix on IsMobHostileToPlayers");
            sc.Seq(new[] { OptHostOwner }, OwnersOn(hostTargets[1], "prefix"), "A1's prefix on IsSyncMob");
            sc.Seq(new[] { OptHostOwner }, OwnersOn(hostTargets[2], "postfix"), "A3's postfix on IsMobNearAnyRemotePlayer");
            sc.Seq(new[] { OptHostOwner }, OwnersOn(hostTargets[3], "prefix"), "A3's prefix on TryActivateHostMobForRemotePlayer");
            sc.Seq(new[] { OptHostOwner }, OwnersOn(hostTargets[3], "postfix"), "A3's postfix on TryActivateHostMobForRemotePlayer");
            sc.Seq(new[] { OptHostOwner }, OwnersOn(hostTargets[4], "transpiler"), "the T2/T3 transpiler on IsAcquirablePlayerCombatTargetForMob");
            sc.True(!Patched(identity, OptHostOwner), "no T1 patch on IsEntityOnCurrentCombatIdentity");
            sc.True(Harmony.GetPatchInfo(hostTargets[0])!.Prefixes.Single().priority == Priority.Last && Harmony.GetPatchInfo(hostTargets[2])!.Postfixes.Single().priority == Priority.First,
                    "prefixes Last, postfixes First (SRC OptHost.cs:313-314)");
            sc.One(sc.Hub(), "^" + P(20) + " transpiler 12 on DeadCellsMultiplayerMod\\.Mobs\\.MobsSynchronization\\.MobsSynchronization::IsAcquirablePlayerCombatTargetForMob\\(dc\\.en\\.Mob,dc\\.Entity,System\\.Boolean\\): sites=2/2 ok$",
                   "the transpiler decides found 2 (1 + 1) in its late install (slot 12)");
            var late = sc.Hub().Where(l => l.StartsWith(Part(20) + " late ", O)).ToList();
            sc.Equal(6, late.Count, "six late lines (A1 2, A3 3, the transpiler 1): " + string.Join(" | ", late.Take(2)));
            var l20 = HookHub.InstallLines().Where(l => l.StartsWith("20\t", O)).ToList();
            sc.Equal(8, l20.Count(l => l.EndsWith("\tlate", O)), "eight install-list rows of part 20 flagged late (the six Harmony records and the two reverse records of end-init)");
            sc.Equal(2, l20.Count(l => l.Contains("\treverse\t", O)), "A1's two reverse patches (HookHub.ReversePatch, gap G-B11-1): " + string.Join(" | ", l20.Where(l => l.Contains("\treverse\t", O))));
            // M1 B11 fixes round 1: every Harmony record of part 20 (target, kind, patch method, owner, priority) is the reviewed SRC
            // pairing and its build/patch-targets.txt row, and A1's reverse copies pair each source with its own stub and delegate;
            // only then does the copy run (M1 B11b, gap G8-B11-1)
            CheckOptRecords(sc, t1: false, client: true, minimap: true);
            CheckTranspilerHelpers(sc, new Dictionary<int, MethodBase> { [12] = hostTargets[4] });
            // checklist K6: OptClient's and OptMinimap's gates are built in row 20's own call; TC_QA_FAULT=CoopOpt@gate:OptClient arms it
            foreach (var (t, owner) in new[] { (typeof(global::OptClient), "OptClient"), (typeof(global::OptMinimap), "OptMinimap") })
            {
                var g = PartGate(t, "Gate");
                sc.True(g != null && g.Module == 20 && g.Owner == owner && g.Policy.Name == "Standard",
                        "row 20's gate " + owner + " (Standard) was built in its own module's call: module " + (g == null ? "none" : g.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            // M1 B12a (gap G11-B12-1 of offline verification, B11 review round 2 finding R2-F1): checklist K6 for the other five of
            // the seven gates, OptHost's HostItem gates A1, A3, T1, T2, T3 (owner computed as "OptHost." + id, the MANUAL row
            // OptHost/HostItem::.ctor): built in row 20's call, Standard, with OptCore's gate sink; TC_QA_FAULT=CoopOpt@gate:OptHost.<id>
            // depends on that attribution
            foreach (var pid in new[] { "A1", "A3", "T1", "T2", "T3" })
            {
                var item = host.GetField(pid, SF)?.GetValue(null);
                var hg = item?.GetType().GetField("Gate")?.GetValue(item) as FaultGate;// null-safe: a missing item fails this check, not the scenario
                sc.True(hg != null && hg.Module == 20 && hg.Owner == "OptHost." + pid && hg.Policy.Name == "Standard" && ReferenceEquals(hg.Sink, global::OptCore.GateSink),
                        "row 20's host item gate OptHost." + pid + " (Standard, OptCore's sink) was built in its own module's call: module " + (hg == null ? "none" : hg.Module.ToString(System.Globalization.CultureInfo.InvariantCulture)) + " owner " + hg?.Owner + " policy " + hg?.Policy.Name);
            }
            var cg = PartGate(typeof(global::OptClient), "Gate");
            if (cg != null)
            {
                var s = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? Part(20) + "@gate:OptClient" : null);
                bool armed = FaultGate.ArmQa(s), threw = false;
                try { try { cg.Ok(); } catch (InvalidOperationException) { threw = true; } }
                finally { FaultGate.ArmQa(null); }
                sc.True(armed && threw, "TC_QA_FAULT=" + Part(20) + "@gate:OptClient arms row 20's real gate (armed=" + armed + ")");
            }
        }

        /// <summary>M1 B9a: install-once's checks of the real parts 16 and 17 after game init. Runs after ModuleHost.GameInit, before the
        /// rollbacks. M1 B10a: row 19 is built, so part 17 gets past its CoopSyncFixes check (CSF Pending at row 17's install, as in
        /// Alpha2) and fails offline at its native subscription; part 16 then fails at game init at its part-17 companion check (no
        /// longer because CoopSyncFixes is absent).</summary>
        private static void B9aInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            sc.True(typeof(ModuleHost).Assembly.GetType("CoopSyncFixes", false) == typeof(global::CoopSyncFixes) && !ModuleHost.Present(ModuleId.SyncFixes),
                    "CoopSyncFixes is built but row 19 failed offline, so it is not Present and the typed FIND form of parts 16, 17 and 25 finds nothing (M1 B10b)");
            // part 17: past its CoopSyncFixes check, failed at its native Hook_Level.attachMob subscription; its own catch undid its patches
            sc.Equal(ModuleState.Failed, ModuleHost.StateOf(ModuleId.Shrine), "part 17 failed");
            var e17 = global::ShrineReplicaPatch.InitializationError ?? "";
            // its subscription is reflected (EventInfo.AddEventHandler), so the part records the TargetInvocationException's text and its
            // native rollback's; ModuleHost's terminal line names the unwrapped NullReferenceException (install-once's row 17 line)
            sc.True(!global::ShrineReplicaPatch.Ready && e17 == "Exception has been thrown by the target of an invocation.; native rollback: Exception has been thrown by the target of an invocation.",
                    "part 17 got past its CoopSyncFixes check and failed at its native subscription (offline: no HashLink VM): " + e17);
            sc.True(!OwnerPatched(ShrineOwner) && ShrineTargets().All(t => !Patched(t, ShrineOwner)), "part 17 left no patch");
            var l17 = lines.Where(l => l.StartsWith("17\t", O)).ToList();
            sc.True(l17.Count == 4 && l17.All(l => !l.Contains("\tinstalled\t", O) && !l.Contains("\tnative\t", O)), "part 17: four Harmony records (its transpiler and three prefixes), none left installed, no native record: " + string.Join(" | ", l17));
            // gap G8-B9-3 (closed with the helper's deletion, M1 B10b): the FIND form keeps FindType's Present condition: the type is in
            // TwinCells.dll, but row 17 failed, so Present(Shrine) is false and part 16's Present(Shrine) ? typeof(ShrineReplicaPatch) : null is null
            sc.True(typeof(ModuleHost).Assembly.GetType("ShrineReplicaPatch", false) != null && !ModuleHost.Present(ModuleId.Shrine),
                    "row 17 failed, so it is not Present although its type exists (the FIND form's condition, PackParts.FindType's)");
            // gap G9-B10-2 (M1 B10b): part 17's reported transpiler CaptureCreator (build/transpilers.tsv slot 8, 1) ran in its own install,
            // past its CoopSyncFixes check and before its failing native subscription, and decided ok
            sc.One(sc.Hub(), "^" + P(17) + " transpiler 8 on DeadCellsMultiplayerMod\\.Mobs\\.MobsSynchronization\\.MobsSynchronization::ConsumeIncomingMobRegistry\\(NetNode\\): sites=1/1 ok$",
                   "part 17's transpiler (slot 8) decides ok in its own install: sites=1/1 (transpiler counts 17 (1), migration design 4.1 row B9)");
            // part 16: deferred at Install, failed at game init at its first companion check (part 17 not present), before any patch or hook
            sc.Equal(ModuleState.Failed, ModuleHost.StateOf(ModuleId.ShrineDeath), "part 16 failed at game init");
            var e16 = global::ShrineLateDeathPatch.InitializationError ?? "";
            sc.True(!global::ShrineLateDeathPatch.Ready && e16 == "Exact companion required: ShrineReplicaPatch", "part 16 failed closed at its first companion check (SRC's text): " + e16);
            sc.True(!OwnerPatched(ShrineDeathOwner) && ShrineDeathTargets().All(t => !Patched(t, ShrineDeathOwner)), "part 16 left no patch (no transpiler on Hook_Mob_onDie, no postfix on part 17's RememberReplica)");
            sc.True(lines.All(l => !l.StartsWith("16\t", O)), "part 16 recorded nothing in HookHub's install list");
            sc.True(sc.Hub().All(l => !l.StartsWith(Part(16) + " transpiler ", O)), "part 16's transpiler (slot 7) made no decision offline: part 17 failed, so part 16 stops before it (its count on CoopSyncFixes' output is G-PATCH's chained dry run, and the native rows')");
        }

        private static readonly string[] SyncFixesOwners = { "local.deadcells.syncfixes.1", "CoopSyncFixes.RouteGeneratedGraphs" };

        /// <summary>M1 B10a: install-once's checks of the real part 19 (CoopSyncFixes). Runs after the install, before the rollbacks.
        /// Offline, part 19 fails at its first native subscription (InitializeWorldJoin's RegisterJoinLevelSeedHook, Hook_Game.loadMainLevel
        /// through HookHub.AddEvent), after the 44 Harmony entries of its sub-features 1-13 in SRC order; ModuleHost rolls those back
        /// through the journal and calls IRollbackAware.AfterRollback (RepairInitializationComplete false).</summary>
        private static void B10aInstalled(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            var lines = HookHub.InstallLines();
            sc.Equal(ModuleState.Failed, ModuleHost.StateOf(ModuleId.SyncFixes), "part 19 failed (offline)");
            var l19 = lines.Where(l => l.StartsWith("19\t", O)).ToList();
            sc.True(l19.Count == 44 && l19.All(l => l.Split('\t')[7] == "rolledBack"), "part 19: 44 Harmony records, all rolled back by the journal: " + string.Join(" | ", l19.Take(2)));
            // gap G9-B10-5 (M1 B10b): every record of CSF's main Harmony instance carries its run-time id local.deadcells.syncfixes.1, the
            // instance InitializeEliteDeathCompletion installs EliteObserveOriginalDeathCallsite with (CoopSyncFixes.EliteDeaths.cs:50) and the
            // id part 16's transpiler names as after (ShrineLateDeathPatch.cs:144); offline CSF stops at InitializeWorldJoin, before that install
            sc.True(l19.All(l => l.Split('\t')[3] == SyncFixesOwners[0]), "part 19's 44 records are all of its Harmony id " + SyncFixesOwners[0] + ": " + string.Join(",", l19.Select(l => l.Split('\t')[3]).Distinct()));
            sc.True(SyncFixesOwners.All(o => !OwnerPatched(o)), "no patch of part 19's two Harmony owners left");
            sc.True(!global::CoopSyncFixes.RepairInitializationComplete, "RepairInitializationComplete is false after the rollback (AfterRollback; SRC CsfRollback's reset step)");
            var err = sc.Hub().Concat(sc.Modules()).FirstOrDefault(l => l.StartsWith(Part(19) + " " + ModuleTable.Row(ModuleId.SyncFixes).Version + " failed: ", O)) ?? "";
            sc.True(err.Contains("rollback complete (44/44 steps)", O), "part 19's failure line names the complete 44-step rollback: " + err);
        }

        private static void InstallOnce(Sc sc, bool switchOne)
        {
            ModuleHost.ReadBuildData(ReadDllResource, out var rows, out var layout, out var missing);
            sc.True(missing.Count == 0, "TwinCells.dll carries its build data: missing [" + string.Join(", ", missing) + "]");
            sc.Equal(8, rows.Count(r => r.SelfAsserted && r.Part == "18-SteamInvite"), "part 18's 8 selfAsserted rows in the build data");
            sc.True(rows.Any(r => r.Slot == 1 && r.Part == "02-DeadCamera" && !r.SelfAsserted && r.Expect.Sites == 5), "part 2's reported transpiler row (slot 1, 5 anchors) in the build data");
            var switches = switchOne
                ? new Dictionary<string, string> { ["TC_CORPSE_ROTATION_DISABLE"] = "1", ["COOP_SYNC_DISABLE_DEAD_CAMERA"] = "1", ["TC_DIAG_DISABLE"] = "1", ["COOP_PACK_DOWNED_ANCHOR_DISABLE"] = "1",
                                                   ["TC_DIALOG_PRESENCE_DISABLE"] = "1", ["COOP_PACK_FLINT_DISABLE"] = "1", ["TC_INVENTORY_DISABLE"] = "1", ["COOP_PACK_LOAD_DISABLE"] = "1",
                                                   ["TC_MOB_REGISTRATION_DISABLE"] = "1", ["COOP_PACK_NETWORK_DISABLE"] = "1", ["TC_PERF_DISABLE"] = "1", ["COOP_PACK_RUNE_DROP_DISABLE"] = "1",
                                                   ["COOP_REVIVE_BOUNDARY_DISABLE"] = "1", ["TC_STEAM_INVITE_DISABLE"] = "1", ["TC_SYNC_FIXES_DISABLE"] = "1",
                                                   ["TC_BOSSOUTRO_DISABLE"] = "1", ["COOP_PACK_BOSS_TARGET_DISABLE"] = "1", ["TC_BRANCH_VISIBILITY_DISABLE"] = "1", ["COOP_PACK_COMBO_DISABLE"] = "1",
                                                   ["TC_NAMEPLATE_DISABLE"] = "1", ["COOP_PACK_PAD_DISABLE"] = "1", ["TC_REVIVE_COST_DISABLE"] = "1",
                                                   ["TC_FRAME_DISABLE"] = "1", ["COOP_PACK_LOBBY_DISABLE"] = "1",
                                                   ["TC_PARTY_HUD_DISABLE"] = "1", ["COOP_PACK_TRANSITION_GATE_DISABLE"] = "1",
                                                   ["TC_SHRINE_DEATH_DISABLE"] = "1", ["COOP_PACK_SHRINE_DISABLE"] = "1",
                                                   ["COOP_PACK_DEATH_SOUND_DISABLE"] = "1", ["COOP_PACK_OPT_DISABLE"] = "1", ["TC_GUIDE_DISABLE"] = "1" }
                : new Dictionary<string, string>();
            // M1 B7b (D-M1-16): TwinCells' data root without a marker beside the Alpha2 pack's folder with one (B7bInstalled reads them)
            if (!switchOne)
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(PadDataDir, "CoopPack"));
                System.IO.File.WriteAllText(System.IO.Path.Combine(PadDataDir, "CoopPack", "CoopPadFix.state"), OldPadMarker);
            }
            var inputs = new ModuleHost.HostInputs
            {
                Dll = "g10", Build = "g10", Transpilers = rows, Layout = layout,
                Environment = n => switches.TryGetValue(n, out var v) ? v : null,
                DataRoot = System.IO.Path.Combine(PadDataDir, "TwinCells"),
            };
            sc.Equal(0, ModuleTable.NotBuilt, "the code table builds every row");
            foreach (var row in ModuleTable.Rows)
                sc.True(row.Built, "row " + row.Number + " has its Create");
            CheckCreates(sc);
            sc.True(ModuleHost.InstallOnce(inputs, sc.Sink), "the first Install runs");
            ExpectStart(sc);
            string row18 = switchOne ? Off(18, "TC_STEAM_INVITE_DISABLE", null)
                                     : "^" + P(18) + " " + Ver(18) + " installed in \\d+ ms: harmony=21 transpilers=6 selfAsserted=6 hooks=0 adopted=21$";
            var expect = Enumerable.Range(1, ModuleTable.Count).ToDictionary(n => n, n => n == 18 ? row18 : "^" + P(n) + " not built$");
            expect[1] = switchOne ? Off(1, "TC_CORPSE_ROTATION_DISABLE", null) : "^" + P(1) + " " + Ver(1) + " installed in \\d+ ms: harmony=1 transpilers=0 breadcrumbs=1 hooks=0 adopted=0$";
            expect[2] = switchOne ? Off(2, "COOP_SYNC_DISABLE_DEAD_CAMERA", "TC_DEAD_CAMERA_DISABLE") : "^" + P(2) + " " + Ver(2) + " installed in \\d+ ms: harmony=1 transpilers=1 breadcrumbs=2 hooks=0 adopted=0$";
            // M1 B5b: part 3 installs its 43 Harmony entries on 23 targets (3 single patches and 20 prefix/finalizer pairs, all with
            // timing on: the G10 child's environment has no COOP_DIAG_TIMING_DISABLE) and part 5 its prefix and postfix
            expect[3] = switchOne ? Off(3, "TC_DIAG_DISABLE", null) : "^" + P(3) + " " + Ver(3) + " installed in \\d+ ms: harmony=43 transpilers=0 hooks=0 adopted=0$";
            expect[5] = switchOne ? Off(5, "COOP_PACK_DOWNED_ANCHOR_DISABLE", "TC_DOWNED_ANCHOR_DISABLE") : "^" + P(5) + " " + Ver(5) + " installed in \\d+ ms: harmony=2 transpilers=0 hooks=0 adopted=0$";
            // M1 B6a: parts 4, 6, 8 and 9 (part 9's entry catches a ChainCache failure, as in Alpha2, so a failed cache would show
            // as installed with harmony=0: harmony=1 here proves the three DCCM file checks and the HookEntry install passed)
            expect[4] = switchOne ? Off(4, "TC_DIALOG_PRESENCE_DISABLE", null) : "^" + P(4) + " " + Ver(4) + " installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$";
            expect[6] = switchOne ? Off(6, "COOP_PACK_FLINT_DISABLE", "TC_FLINT_DISABLE") : "^" + P(6) + " " + Ver(6) + " installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$";
            expect[8] = switchOne ? Off(8, "TC_INVENTORY_DISABLE", null) : "^" + P(8) + " " + Ver(8) + " installed in \\d+ ms: harmony=3 transpilers=3 hooks=0 adopted=0$";
            expect[9] = switchOne ? Off(9, "COOP_PACK_LOAD_DISABLE", "TC_LOAD_DISABLE") : "^" + P(9) + " " + Ver(9) + " installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$";
            // M1 B6b: parts 11 and 15 (one reported transpiler each), 12 (one prefix) and 13 (one prefix on two targets)
            expect[11] = switchOne ? Off(11, "TC_MOB_REGISTRATION_DISABLE", null) : "^" + P(11) + " " + Ver(11) + " installed in \\d+ ms: harmony=1 transpilers=1 hooks=0 adopted=0$";
            expect[12] = switchOne ? Off(12, "COOP_PACK_NETWORK_DISABLE", "TC_NETWORK_DISABLE") : "^" + P(12) + " " + Ver(12) + " installed in \\d+ ms: harmony=1 transpilers=0 hooks=0 adopted=0$";
            expect[13] = switchOne ? Off(13, "TC_PERF_DISABLE", null) : "^" + P(13) + " " + Ver(13) + " installed in \\d+ ms: harmony=2 transpilers=0 hooks=0 adopted=0$";
            expect[15] = switchOne ? Off(15, "COOP_PACK_RUNE_DROP_DISABLE", "TC_RUNE_DROP_DISABLE") : "^" + P(15) + " " + Ver(15) + " installed in \\d+ ms: harmony=1 transpilers=1 hooks=0 adopted=0$";
            // gap G5-B6-2: part 14's offline failure is the NullReferenceException of the native add accessor reached through
            // HookHub.AddEvent (GameProxy's Hook_Entity.add_applyAttackResult needs the HashLink VM), nothing earlier
            expect[14] = switchOne ? Off(14, "COOP_REVIVE_BOUNDARY_DISABLE", "TC_REVIVE_BOUNDARY_DISABLE") : "^" + P(14) + " " + Ver(14) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(0/0 steps\\)$";
            // M1 B7a: parts 22 (a postfix and three prefixes, one of them on two targets) and 23 (four postfixes, one transpiler on
            // two targets); parts 21 and 24 fail closed offline at their native subscription (the GameProxy add accessor needs the
            // HashLink VM, as part 14's), after their own catch undid their Harmony patches through HookHub.Unpatch
            expect[21] = switchOne ? Off(21, "TC_BOSSOUTRO_DISABLE", null) : "^" + P(21) + " " + Ver(21) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(3/3 steps\\)$";
            expect[22] = switchOne ? Off(22, "COOP_PACK_BOSS_TARGET_DISABLE", "TC_BOSS_TARGET_DISABLE") : "^" + P(22) + " " + Ver(22) + " installed in \\d+ ms: harmony=4 transpilers=0 hooks=0 adopted=0$";
            expect[23] = switchOne ? Off(23, "TC_BRANCH_VISIBILITY_DISABLE", null) : "^" + P(23) + " " + Ver(23) + " installed in \\d+ ms: harmony=6 transpilers=2 hooks=0 adopted=0$";
            expect[24] = switchOne ? Off(24, "COOP_PACK_COMBO_DISABLE", "TC_COMBO_DISABLE") : "^" + P(24) + " " + Ver(24) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(8/8 steps\\)$";
            // M1 B7b: parts 26 (two postfixes) and 29 (a prefix, a prefix and postfix, a postfix on three targets); part 27 fails closed
            // offline at its first native subscription (the GameProxy add accessor needs the HashLink VM, as part 14's), nothing recorded
            expect[26] = switchOne ? Off(26, "TC_NAMEPLATE_DISABLE", null) : "^" + P(26) + " " + Ver(26) + " installed in \\d+ ms: harmony=2 transpilers=0 hooks=0 adopted=0$";
            expect[27] = switchOne ? Off(27, "COOP_PACK_PAD_DISABLE", "TC_PAD_DISABLE") : "^" + P(27) + " " + Ver(27) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(0/0 steps\\)$";
            expect[29] = switchOne ? Off(29, "TC_REVIVE_COST_DISABLE", null) : "^" + P(29) + " " + Ver(29) + " installed in \\d+ ms: harmony=4 transpilers=0 hooks=0 adopted=0$";
            // M1 B8a: part 7 installs four Harmony patches (its player colours fail at their native subscription offline and the entry
            // swallows it, as in Alpha2); part 10 installs REFRESH (3) and CAP (6); its UI undid its own patches, COLOR refused.
            // M2 B11 GC2: part 7's GC root tail receiver is no Harmony patch (four)
            expect[7] = switchOne ? Off(7, "TC_FRAME_DISABLE", null) : "^" + P(7) + " " + Ver(7) + " installed in \\d+ ms: harmony=4 transpilers=0 hooks=0 adopted=0$";
            expect[10] = switchOne ? Off(10, "COOP_PACK_LOBBY_DISABLE", "TC_LOBBY_DISABLE") : "^" + P(10) + " " + Ver(10) + " installed in \\d+ ms: harmony=9 transpilers=0 hooks=0 adopted=0$";
            // M1 B8b: part 28 installs five Harmony patches; part 30 fails closed offline at its first native subscription (the GameProxy
            // add accessor needs the HashLink VM, as part 14's), after its own catch undid its two Harmony patches through HookHub.Unpatch
            expect[28] = switchOne ? Off(28, "TC_PARTY_HUD_DISABLE", null) : "^" + P(28) + " " + Ver(28) + " installed in \\d+ ms: harmony=5 transpilers=0 hooks=0 adopted=0$";
            expect[30] = switchOne ? Off(30, "COOP_PACK_TRANSITION_GATE_DISABLE", "TC_TRANSITION_GATE_DISABLE") : "^" + P(30) + " " + Ver(30) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(2/2 steps\\)$";
            // M1 B9a: part 16 is the game-init row (deferred at Install, it installs at game init); before B10 part 17 failed closed at its
            // CoopSyncFixes check (row 19 was not built), before anything was patched or hooked (0/0 steps)
            expect[16] = switchOne ? Off(16, "TC_SHRINE_DEATH_DISABLE", null) : "^" + P(16) + " " + Ver(16) + " deferred to game init$";
            // M1 B10a: row 19 is built and Pending at row 17's install, so part 17 passes its CoopSyncFixes check and fails closed offline at its
            // first native subscription (the GameProxy add accessor needs the HashLink VM, as part 14's), after its four Harmony entries
            expect[17] = switchOne ? Off(17, "COOP_PACK_SHRINE_DISABLE", "TC_SHRINE_DISABLE") : "^" + P(17) + " " + Ver(17) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(4/4 steps\\)$";
            // M1 B9b: part 25 fails closed offline at its first native subscription (the GameProxy add accessor needs the HashLink VM, as
            // part 14's), after its own catch undid its three Harmony patches through HookHub.Unpatch
            expect[25] = switchOne ? Off(25, "COOP_PACK_DEATH_SOUND_DISABLE", "TC_DEATH_SOUND_DISABLE") : "^" + P(25) + " " + Ver(25) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(3/3 steps\\)$";
            // M1 B10a: part 19 fails closed offline at its first native subscription (InitializeWorldJoin's Hook_Game.loadMainLevel, through
            // HookHub.AddEvent: the GameProxy add accessor needs the HashLink VM, as part 14's), after the 44 Harmony entries of sub-features
            // 1-13 in SRC order; Initialize throws (SRC has no catch there), so ModuleHost rolls the module back through its journal
            expect[19] = switchOne ? Off(19, "TC_SYNC_FIXES_DISABLE", null) : "^" + P(19) + " " + Ver(19) + " failed: Object reference not set to an instance of an object\\.; rollback complete \\(44/44 steps\\)$";
            // M1 B11-pre: part 20 installs OptClient's prefix and finalizer on MobsSynchronization.Hook_Mob_preUpdate and OptMinimap's two prefixes;
            // OptHost only binds at Initialize (its patches are the late installs of its IOnGameEndInit receiver, B11preInstalled)
            expect[20] = switchOne ? Off(20, "COOP_PACK_OPT_DISABLE", "TC_OPT_DISABLE") : "^" + P(20) + " " + Ver(20) + " installed in \\d+ ms: harmony=4 transpilers=0 hooks=0 adopted=0$";
            // Part 31 attempts the native attach hook by default and fails closed offline.
            expect[31] = switchOne ? Off(31, "TC_GUIDE_DISABLE", null) : Failed(31, "Object reference not set to an instance of an object\\.", "rollback complete \\(0/0 steps\\)");
            ExpectTerminals(sc, expect);
            ExpectSummary(sc, switchOne ? Summary(0, 0, ModuleTable.Count, 0, 0, 0) : Summary(21, 1, 0, 9, 0, 117, transpilers: 14, adopted: 21));
            sc.True(!global::TwinCells.CoopGuide.CoopGuidePart.Listed, "a switched-off or failed guide leaves its Options controls hidden");
            var pin = DeadBaseMethod("PinAnchoredGroundedCorpse");
            var ensure = DeadBaseMethod("EnsureViewportTracksHero");
            var resolve = AnchorMethod();
            if (switchOne)
            {
                sc.True(!Patched(pin) && !Patched(ensure), "every built row off: no part patch and no breadcrumb patch on the two DeadBase targets");
                sc.True(DiagTargets().Count == 0 && !Patched(resolve), "every built row off: no patch of parts 3 and 5");
                sc.True(!Patched(DiagFrameTarget()) && !Patched(FlintTarget()) && InventoryTargets().All(x => !Patched(x)) && !LoadPatched(), "every built row off: no patch of parts 4, 6, 8 and 9");
                sc.True(!B6bPatched(), "every built row off: no patch of parts 11, 12, 13 and 15");
                sc.True(!OwnerPatched(OutroOwner) && !OwnerPatched(NemesisOwner) && !OwnerPatched(BranchOwner) && !OwnerPatched(ComboOwner), "every built row off: no patch of parts 21, 22, 23 and 24");
                sc.True(!OwnerPatched(NameplateOwner) && !OwnerPatched(ReviveCostOwner), "every built row off: no patch of parts 26 and 29");
                sc.True(FrameOwners.Concat(LobbyOwners).All(o => !OwnerPatched(o)), "every built row off: no patch of parts 7 and 10");
                sc.True(!OwnerPatched(PartyHudOwner) && !OwnerPatched(TransitionGateOwner), "every built row off: no patch of parts 28 and 30");
                sc.True(!OwnerPatched(ShrineDeathOwner) && !OwnerPatched(ShrineOwner) && ModuleHost.StateOf(ModuleId.ShrineDeath) == ModuleState.Off && ModuleHost.StateOf(ModuleId.Shrine) == ModuleState.Off,
                        "every built row off: parts 16 and 17 are Off with no patch (M1 B9a)");
                sc.True(!OwnerPatched(DeathSoundOwner) && ModuleHost.StateOf(ModuleId.DeathSound) == ModuleState.Off, "every built row off: part 25 is Off with no patch (M1 B9b)");
                sc.True(OptOwners.All(o => !OwnerPatched(o)) && ModuleHost.StateOf(ModuleId.Opt) == ModuleState.Off, "every built row off: part 20 is Off with no patch of its three owners (M1 B11-pre)");
                sc.Equal(ModuleState.Off, ModuleHost.StateOf(ModuleId.SyncFixes), "row 19 is Off (TC_SYNC_FIXES_DISABLE; M1 B10a: built, before it Off ahead of NotBuilt by pre-pass rule 3)");
            }
            else
            {
                sc.One(sc.Hub(), "^" + P(2) + " transpiler 1 on DeadCellsMultiplayerMod\\.DeadBase::EnsureViewportTracksHero\\(System\\.Boolean\\): sites=5/5 ok$", "part 2's transpiler decides ok in its own install");
                sc.Seq(new[] { CorpseOwner }, OwnersOn(pin, "postfix"), "part 1's postfix on PinAnchoredGroundedCorpse");
                sc.Seq(new[] { HookHub.BreadcrumbOwner }, OwnersOn(pin, "prefix"), "HookHub's p1.pin.target breadcrumb prefix");
                sc.Seq(new[] { CameraOwner }, OwnersOn(ensure, "transpiler"), "part 2's transpiler on EnsureViewportTracksHero");
                sc.Seq(new[] { HookHub.BreadcrumbOwner }, OwnersOn(ensure, "prefix"), "HookHub's p2.ensure.enter breadcrumb prefix");
                sc.Seq(new[] { HookHub.BreadcrumbOwner }, OwnersOn(ensure, "finalizer"), "HookHub's p2.ensure.exit breadcrumb finalizer");
                var crumbs = HookHub.InstallLines().Where(l => l.EndsWith("\tbreadcrumb", StringComparison.Ordinal)).ToList();
                sc.Equal(3, crumbs.Count, "three install-list rows flagged breadcrumb: " + string.Join(" | ", crumbs));
                sc.True(HookHub.InstallLines().All(l => !l.StartsWith("14\t", StringComparison.Ordinal) || !l.Contains("\tinstalled\t", StringComparison.Ordinal)), "part 14 left no installed record");
                // M1 B5b: part 3's owner CoopDiag.U13 on its 23 targets (SRC CoopDiagHooks.cs:64-89), part 5's on ResolveLocalDownedAnchor
                var diag = DiagTargets();
                sc.Equal(23, diag.Count, "part 3 patches 23 targets as CoopDiag.U13: " + string.Join(", ", diag.Take(4)));
                // M1 B7a: part 23's frame postfix (SRC CoopBranchVisibilityPatch.cs:121) is on ModEntry.OnFrameUpdate too
                sc.Seq(new[] { BranchOwner, DiagOwner, LobbyCapOwner, PartyHudOwner }, OwnersOn(DiagFrameTarget(), "postfix"), "part 3's heartbeat postfix, part 23's frame postfix, part 10's CAP postfix (M1 B8a; LobbyUi's Last postfix was undone by its own rollback offline) and part 28's frame postfix (M1 B8b; part 30's was undone by its own catch) on ModEntry.OnFrameUpdate");
                sc.Equal(43, HookHub.InstallLines().Count(l => l.StartsWith("03\t", StringComparison.Ordinal) && l.Contains("\tinstalled\t", StringComparison.Ordinal)), "part 3's 43 installed records");
                sc.Seq(new[] { AnchorOwner }, OwnersOn(resolve, "prefix"), "part 5's prefix on ModEntry.ResolveLocalDownedAnchor");
                sc.Seq(new[] { AnchorOwner }, OwnersOn(resolve, "postfix"), "part 5's postfix on ModEntry.ResolveLocalDownedAnchor");
                // M1 B6a: parts 4, 6, 8 and 9 (owners from SRC DialogPresencePatch.cs:40, CoopFlintFix.cs:16, InventorySlotPatch.cs:17, ChainCache.cs:61)
                var postfixes = Harmony.GetPatchInfo(LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "PresentRemotePresence"))!.Postfixes;
                sc.True(postfixes.Single(x => x.owner == DialogOwner).priority == Priority.Last, "part 4's postfix has Priority.Last (SRC DialogPresencePatch.cs:113)");
                sc.Equal(1, HookHub.InstallLines().Count(l => l.StartsWith("04\t", StringComparison.Ordinal) && l.Contains("\tinstalled\t", StringComparison.Ordinal)), "part 4's one installed record");
                sc.Seq(new[] { FlintOwner }, OwnersOn(FlintTarget(), "prefix"), "part 6's prefix on the three-parameter KingWeaponSupport.RequiresVisualOnlyRemoteReplay");
                foreach (var it in InventoryTargets())
                    sc.Seq(new[] { InventoryOwner }, OwnersOn(it, "transpiler"), "part 8's transpiler on " + HookHub.TargetKey(it));
                sc.Equal(3, sc.Hub().Count(l => Regex.IsMatch(l, "^" + P(8) + " transpiler [234] on NetNode::(HandleLine|TryConsumeRemoteWeaponSnapshots|ClearRemoteRoomMarkers)\\(.*\\): sites=1/1 ok$")), "part 8's three transpilers decide ok in its own install (slots 2-4)");
                sc.Seq(new[] { LoadOwner }, OwnersOn(LoadTarget()!, "prefix"), "part 9's prefix on the DCCM-internal HashlinkHookManager.HookEntry");
                sc.True(Harmony.GetPatchInfo(LoadTarget()!)!.Prefixes.Single().priority == Priority.Last, "part 9's prefix has Priority.Last (SRC ChainCache.cs:176)");
                sc.True(global::ChainCache.Ready && !global::ChainCache.Disabled && global::ChainCache.InitializationError == null && !global::ChainCache.SwitchedOff, "part 9's cache is ready (its DCCM file checks passed): error " + (global::ChainCache.InitializationError ?? "none"));
                // M1 B6 fixes round 1 (finding "install-once checks the Ready/Disabled state of parts 9, 11, 12, 13 and 15 but not
                // 4, 6 and 8"): every built row's own state alike (part 4 publishes, else its postfix returns at once every frame)
                sc.True(global::DialogPresencePatch.ReadyToRun && !global::DialogPresencePatch.Disabled && global::DialogPresencePatch.InitializationError == null, "part 4 is ready to run: error " + (global::DialogPresencePatch.InitializationError ?? "none"));
                sc.True(global::CoopFlintFix.Ready && !global::CoopFlintFix.Disabled && global::CoopFlintFix.InitializationError == null, "part 6 is ready: error " + (global::CoopFlintFix.InitializationError ?? "none"));
                sc.True(global::InventorySlotPatch.Ready && !global::InventorySlotPatch.Disabled && global::InventorySlotPatch.InitializationError == null, "part 8 is ready: error " + (global::InventorySlotPatch.InitializationError ?? "none"));
                // M1 B6b: parts 11, 12, 13 and 15 (owners from SRC MobRegistrationPatch.cs:17, MobMoveQueuePatch.cs:16, PerfPatches.cs:38,
                // RuneDropPatch.cs:26); the two reported transpilers decide ok in their own installs (build/transpilers.tsv slots 5, 6)
                sc.Seq(new[] { MobRegOwner }, OwnersOn(MobRegTarget(), "transpiler"), "part 11's transpiler on MobsSynchronization.AddTrackedMobLocked");
                sc.One(sc.Hub(), "^" + P(11) + " transpiler 5 on DeadCellsMultiplayerMod\\.Mobs\\.MobsSynchronization\\.MobsSynchronization::AddTrackedMobLocked\\(dc\\.en\\.Mob\\): sites=1/1 ok$", "part 11's transpiler decides ok in its own install (slot 5)");
                sc.True(global::MobRegistrationPatch.Ready && !global::MobRegistrationPatch.Disabled && global::MobRegistrationPatch.InitializationError == null, "part 11 is ready: error " + (global::MobRegistrationPatch.InitializationError ?? "none"));
                sc.Seq(new[] { NetworkOwner }, OwnersOn(NetworkTarget(), "prefix"), "part 12's prefix on the closed LatestValueQueue<(int,int),MobMoveSnapshot>.Upsert");
                sc.True(global::MobMoveQueuePatch.Ready && !global::MobMoveQueuePatch.Disabled && global::MobMoveQueuePatch.InitializationError == null, "part 12 is ready: error " + (global::MobMoveQueuePatch.InitializationError ?? "none"));
                foreach (var pt in PerfTargets())
                    sc.Seq(new[] { PerfOwner }, OwnersOn(pt, "prefix"), "part 13's prefix on BossSyncHelpers." + pt.Name);
                sc.Equal(2, HookHub.InstallLines().Count(l => l.StartsWith("13\t", StringComparison.Ordinal) && l.Contains("\tinstalled\t", StringComparison.Ordinal)), "part 13's two installed records (one prefix on two targets)");
                sc.True(global::PerfPatches.Ready && !global::PerfPatches.Disabled && global::PerfPatches.InitializationError == null, "part 13 is ready: error " + (global::PerfPatches.InitializationError ?? "none"));
                // part 13's prefix is one method on two targets (D-M1-03): Harmony injects the __originalMethod the parts pass added,
                // and each target counts on its own sub-slot (TwinCells.PatchMethods.tsv); a null mob goes to the original (false)
                var perfRows = (ReadDllResource("TwinCells.PatchMethods.tsv") ?? new List<string>()).Select(l => l.Split('\t')).Where(c => c.Length >= 6 && c[2] == "13-Perf" && c[4] == "PerfPatches::BeforeIsBoss").ToList();
                int SubOf(string name) { var r = perfRows.FirstOrDefault(c => c[5].EndsWith("::" + name + "(dc.en.Mob)", StringComparison.Ordinal)); return r == null ? -1 : int.Parse(r[1], System.Globalization.CultureInfo.InvariantCulture); }
                int perfSlot = perfRows.Count == 3 ? int.Parse(perfRows[0][0], System.Globalization.CultureInfo.InvariantCulture) : -1;
                int bossSub = SubOf("IsBossMob"), twinSub = SubOf("IsBossEncounterCombatant");
                sc.True(perfSlot > 0 && bossSub > 0 && twinSub > 0 && bossSub != twinSub && perfRows.Any(c => c[1] == "0" && c[3] == "direct"), "part 13's counter rows: one slot, a direct sub 0 and one sub per target: " + string.Join(" | ", perfRows.Select(c => string.Join(",", c.Take(4)))));
                if (perfSlot > 0 && bossSub > 0 && twinSub > 0)
                {
                    var targets13 = PerfTargets();
                    long b0 = PatchCounters.Read(perfSlot, bossSub), t0 = PatchCounters.Read(perfSlot, twinSub), d0 = PatchCounters.Read(perfSlot, 0);
                    bool boss = (bool)targets13[0].Invoke(null, new object?[] { null })!, twin = (bool)targets13[1].Invoke(null, new object?[] { null })!;
                    sc.True(!boss && !twin, "IsBossMob(null) and IsBossEncounterCombatant(null) answer false through the prefix and the original");
                    sc.True(PatchCounters.Read(perfSlot, bossSub) == b0 + 1 && PatchCounters.Read(perfSlot, twinSub) == t0 + 1 && PatchCounters.Read(perfSlot, 0) == d0,
                            "each target counts on its own sub-slot (" + perfSlot + "/" + bossSub + " IsBossMob, " + perfSlot + "/" + twinSub + " IsBossEncounterCombatant), the direct sub-slot not");
                }
                sc.Seq(new[] { RuneOwner }, OwnersOn(RuneTarget(), "transpiler"), "part 15's transpiler on CoopAdvancedHardening.ApplyPendingPermanentProgress");
                sc.One(sc.Hub(), "^" + P(15) + " transpiler 6 on DeadCellsMultiplayerMod\\.AdvancedCoop\\.CoopAdvancedHardening::ApplyPendingPermanentProgress\\(\\): sites=1/1 ok$", "part 15's transpiler decides ok in its own install (slot 6)");
                sc.True(global::RuneDropPatch.Ready && !global::RuneDropPatch.Disabled && global::RuneDropPatch.InitializationError == null, "part 15 is ready: error " + (global::RuneDropPatch.InitializationError ?? "none"));
                // gap G5-B6-2: part 14 failed at its native subscription, through HookHub.AddEvent
                var reviveError = global::CoopReviveFix.InitializationError ?? "";
                // Door controls also exercise this accessor. After Harmony detaches, its managed trampoline
                // can still appear in the stack of the original GameProxy add method.
                bool nativeAdd = reviveError.Contains("at dc.Hook_Entity.add_applyAttackResult(", StringComparison.Ordinal) ||
                    reviveError.Contains("dc.Hook_Entity::add_applyAttackResult>(hook_applyAttackResult ", StringComparison.Ordinal);
                sc.True(nativeAdd && reviveError.Contains("System.NullReferenceException", StringComparison.Ordinal) &&
                        reviveError.Contains("at TwinCells.Platform.HookHub.AddEvent(", StringComparison.Ordinal),
                        "part 14 failed in the native add accessor through HookHub.AddEvent: " + reviveError.Replace("\r", " ").Replace("\n", " "));
                // M1 B8a (gap G7-B8-1): a check group that throws is a failure of that group; the rollbacks below still run
                Guarded(sc, "B7aInstalled", B7aInstalled);
                Guarded(sc, "B7bInstalled", B7bInstalled);
                Guarded(sc, "B8aInstalled", B8aInstalled);
                Guarded(sc, "B8bInstalled", B8bInstalled);
                Guarded(sc, "B9bInstalled", B9bInstalled);
                Guarded(sc, "B10aInstalled", B10aInstalled);
                Guarded(sc, "B11preInstalled", B11preInstalled);
            }
            var adoptedLines = sc.Hub().Where(l => l.StartsWith(Part(18) + " adopted ", StringComparison.Ordinal)).ToList();
            sc.Equal(switchOne ? 0 : 21, adoptedLines.Count, "the worker's parent patches are adopted (one line each): " + string.Join(" | ", adoptedLines.Take(3)));
            sc.True(adoptedLines.All(l => l.Contains(" " + WorkerParentOwner + "::CoopSteamPresenceProposal.SteamInviteRuntime::", StringComparison.Ordinal) &&
                                          l.EndsWith(" (installed outside HookHub during its transaction)", StringComparison.Ordinal)), "each adopted patch is the worker's parent owner's");
            sc.Equal(switchOne ? 0 : 6, adoptedLines.Count(l => l.Contains(" adopted transpiler ", StringComparison.Ordinal)), "six adopted transpilers (S1, S2, S6, S7, S12, S13)");
            sc.True(!ModuleHost.InstallOnce(inputs, sc.Sink), "a second Install does nothing");
            sc.One(sc.Modules(), "^install called again: ignored \\(modules install once per process\\)$", "the re-run line");
            ModuleHost.Frame(0.016);
            sc.None(sc.Modules(), "frame (fault|switched off)", "part 18's frame (SteamInviteRuntime.Tick without a network session) runs without a fault");
            ModuleHost.GameInit();
            ModuleHost.GameInit();
            sc.One(sc.Modules(), switchOne ? "^game init: deferred=0$" : "^game init: deferred=1$", "the game-init delivery line (M1 B9a: part 16 is the one deferred row unless switched off)");
            sc.One(sc.Modules(), "^game init again: ignored$", "a second delivery");
            if (!switchOne)
            {
                sc.One(sc.Modules(), "^" + P(16) + " failed at game init: Exact companion required: ShrineReplicaPatch; rollback complete \\(0/0 steps\\)$",
                       "part 16 fails closed at game init: part 17 failed (M1 B10a: offline at its native subscription, past its CoopSyncFixes check), so it is no companion");
                Guarded(sc, "B9aInstalled", B9aInstalled);
            }
            var present = switchOne ? new int[0] : new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15, 18, 20, 22, 23, 26, 28, 29 };
            for (int n = 1; n <= ModuleTable.Count; n++)
                sc.True(Present(n) == present.Contains(n), "row " + n + (present.Contains(n) ? " present" : " not present"));
            if (!switchOne)
            {
                // the adopted records roll back through HookHub (21 steps), and nothing of the worker's owner is left
                var rb = HookHub.Rollback(ModuleId.SteamInvite);
                sc.True(rb.Complete && rb.Steps == 21 && rb.Done == 21, "part 18 rolls back: " + rb.Text);
                var left = Harmony.GetAllPatchedMethods().Where(mm => Patched(mm, WorkerParentOwner)).Select(mm => HookHub.TargetKey(mm)).ToList();
                sc.True(left.Count == 0, "no patch of " + WorkerParentOwner + " left: " + string.Join(", ", left));
                // M1 B8a: parts 7 and 10 roll back first, through HookHub (their prefixes share NetNode.HandleLine and ModEntry.OnFrameUpdate with parts 8 and 3, 4, 23, whose "nothing left" checks follow) (4 steps; part 10's records: its UI's own undone ones are no-op steps)
                // M2 B11 GC2: part 7 has 4 steps again (its GC root tail receiver is outside the HookHub journal and stays registered)
                var rb7 = HookHub.Rollback(ModuleId.Frame);
                sc.True(rb7.Complete && rb7.Steps == 4 && rb7.Done == 4, "part 7 rolls back: " + rb7.Text);
                var rb10 = HookHub.Rollback(ModuleId.Lobby);
                sc.True(rb10.Complete && rb10.Steps == rb10.Done && rb10.Steps >= 9, "part 10 rolls back: " + rb10.Text);
                sc.True(FrameOwners.Concat(LobbyOwners).All(o => !OwnerPatched(o)), "no patch of parts 7 and 10 left");
                // M1 B8b: part 28 rolls back here too (its prefix shares NetNode.HandleLine with part 8, its postfix ModEntry.OnFrameUpdate
                // with parts 3, 4 and 23) (5 steps); part 30 failed with nothing left
                var rb28 = HookHub.Rollback(ModuleId.PartyHud);
                sc.True(rb28.Complete && rb28.Steps == 5 && rb28.Done == 5, "part 28 rolls back: " + rb28.Text);
                sc.True(!OwnerPatched(PartyHudOwner) && !OwnerPatched(TransitionGateOwner), "no patch of parts 28 and 30 left");
                // M1 B5a: parts 1 and 2 roll back with their breadcrumb records (2 and 3 steps), and nothing is left on the targets
                var rb1 = HookHub.Rollback(ModuleId.CorpseRotation);
                sc.True(rb1.Complete && rb1.Steps == 2 && rb1.Done == 2, "part 1 rolls back (postfix + breadcrumb prefix): " + rb1.Text);
                var rb2 = HookHub.Rollback(ModuleId.DeadCamera);
                sc.True(rb2.Complete && rb2.Steps == 3 && rb2.Done == 3, "part 2 rolls back (transpiler + breadcrumb prefix and finalizer): " + rb2.Text);
                sc.True(!Patched(pin) && !Patched(ensure), "no patch left on the two DeadBase targets: " + string.Join(",", OwnersOn(pin, "prefix").Concat(OwnersOn(ensure, "prefix"))));
                // M1 B5b: parts 3 and 5 roll back through HookHub (43 and 2 steps), and nothing of their owners is left
                var rb3 = HookHub.Rollback(ModuleId.Diag);
                sc.True(rb3.Complete && rb3.Steps == 43 && rb3.Done == 43, "part 3 rolls back: " + rb3.Text);
                var rb5 = HookHub.Rollback(ModuleId.DownedAnchor);
                sc.True(rb5.Complete && rb5.Steps == 2 && rb5.Done == 2, "part 5 rolls back: " + rb5.Text);
                sc.True(DiagTargets().Count == 0 && !Patched(resolve), "no patch of parts 3 and 5 left");
                // M1 B6a: parts 4, 6, 8 and 9 roll back through HookHub (1, 1, 3 and 1 steps), and nothing of their owners is left
                var rb4 = HookHub.Rollback(ModuleId.DialogPresence);
                sc.True(rb4.Complete && rb4.Steps == 1 && rb4.Done == 1, "part 4 rolls back: " + rb4.Text);
                var rb6 = HookHub.Rollback(ModuleId.Flint);
                sc.True(rb6.Complete && rb6.Steps == 1 && rb6.Done == 1, "part 6 rolls back: " + rb6.Text);
                var rb8 = HookHub.Rollback(ModuleId.Inventory);
                sc.True(rb8.Complete && rb8.Steps == 3 && rb8.Done == 3, "part 8 rolls back: " + rb8.Text);
                var rb9 = HookHub.Rollback(ModuleId.Load);
                sc.True(rb9.Complete && rb9.Steps == 1 && rb9.Done == 1, "part 9 rolls back: " + rb9.Text);
                // M1 B7a: part 23's frame postfix is still on OnFrameUpdate here (it rolls back below), so that target is read by owner
                sc.True(!Patched(LegacyMethod("DeadCellsMultiplayerMod.ModEntry", "PresentRemotePresence"), DialogOwner) && !Patched(DiagFrameTarget(), DiagOwner) && !Patched(FlintTarget()) && InventoryTargets().All(x => !Patched(x)) && !LoadPatched(), "no patch of parts 4, 6, 8 and 9 left");
                // M1 B6b: parts 11, 12, 13 and 15 roll back through HookHub (1, 1, 2 and 1 steps), and nothing of their owners is left
                var rb11 = HookHub.Rollback(ModuleId.MobRegistration);
                sc.True(rb11.Complete && rb11.Steps == 1 && rb11.Done == 1, "part 11 rolls back: " + rb11.Text);
                var rb12 = HookHub.Rollback(ModuleId.Network);
                sc.True(rb12.Complete && rb12.Steps == 1 && rb12.Done == 1, "part 12 rolls back: " + rb12.Text);
                var rb13 = HookHub.Rollback(ModuleId.Perf);
                sc.True(rb13.Complete && rb13.Steps == 2 && rb13.Done == 2, "part 13 rolls back: " + rb13.Text);
                var rb15 = HookHub.Rollback(ModuleId.RuneDrop);
                sc.True(rb15.Complete && rb15.Steps == 1 && rb15.Done == 1, "part 15 rolls back: " + rb15.Text);
                sc.True(!B6bPatched(), "no patch of parts 11, 12, 13 and 15 left");
                // M1 B7a: parts 22 and 23 roll back through HookHub (4 and 6 steps); parts 21 and 24 failed with nothing left
                var rb22 = HookHub.Rollback(ModuleId.BossTarget);
                sc.True(rb22.Complete && rb22.Steps == 4 && rb22.Done == 4, "part 22 rolls back: " + rb22.Text);
                var rb23 = HookHub.Rollback(ModuleId.BranchVisibility);
                sc.True(rb23.Complete && rb23.Steps == 6 && rb23.Done == 6, "part 23 rolls back: " + rb23.Text);
                sc.True(!OwnerPatched(OutroOwner) && !OwnerPatched(NemesisOwner) && !OwnerPatched(BranchOwner) && !OwnerPatched(ComboOwner) && !Patched(DiagFrameTarget()), "no patch of parts 21, 22, 23 and 24 left (nothing on ModEntry.OnFrameUpdate)");
                // M1 B7b: parts 26 and 29 roll back through HookHub (2 and 4 steps); part 27 failed with nothing recorded
                var rb26 = HookHub.Rollback(ModuleId.Nameplate);
                sc.True(rb26.Complete && rb26.Steps == 2 && rb26.Done == 2, "part 26 rolls back: " + rb26.Text);
                var rb29 = HookHub.Rollback(ModuleId.ReviveCost);
                sc.True(rb29.Complete && rb29.Steps == 4 && rb29.Done == 4, "part 29 rolls back: " + rb29.Text);
                sc.True(!OwnerPatched(NameplateOwner) && !OwnerPatched(ReviveCostOwner) && NameplateTargets().All(t => !Patched(t)) && ReviveCostTargets().All(t => !Patched(t)), "no patch of parts 26 and 29 left");
                // M1 B11-pre: part 20 rolls back through HookHub: OptClient's 2 and OptMinimap's 2 records of its transaction and the 6 late
                // records of OptHost's end-init install (the two reverse records are no rollback step, HookHub.ReversePatch); nothing is left
                var rb20 = HookHub.Rollback(ModuleId.Opt);
                sc.True(rb20.Complete && rb20.Steps == rb20.Done && rb20.Steps >= 10, "part 20 rolls back: " + rb20.Text);
                sc.True(OptOwners.All(o => !OwnerPatched(o)), "no patch of part 20's three owners left");
            }
        }

        private static void Subset(Sc sc)
        {
            sc.Install(3, 19, 22);
            ExpectStart(sc, 3);
            ExpectTerminals(sc, Defaults(rows: new[] { 3, 19, 22 }));
            ExpectSummary(sc, Sum(rows: new[] { 3, 19, 22 }));
            sc.Equal(ModuleState.NotBuilt, State(1), "an unlisted row is NotBuilt");
            sc.True(!Present(1), "and absent");
            ModuleHost.Frame(0.016);
            sc.Seq(new[] { 19, 22 }, World.FrameOrder, "only listed frame modules");
        }

        private static void ModuleLog(Sc sc)
        {
            sc.Overrides.DataRoot = "g10-data";
            World.PlanFor(11).AfterInit = e => e.Ctx.Log("hello from the stub");
            sc.Install();
            sc.One(sc.Modules(), "^CoopMobRegistrationFix: hello from the stub$", "a module's own line");
            var ctx = World.Entries[11]!.Ctx;
            sc.True(ctx.Id == ModuleId.MobRegistration && ctx.Name == "CoopMobRegistrationFix" && ctx.Version == "0.1.0-candidate" && ctx.DataRoot == "g10-data", "context fields");
        }

        private static void HostError(Sc sc)
        {
            if (!TranspilerRow.TryParse("9\t99-Nope\tA.B::C\tA.B::D()\t1\treported\t-", out var bad, out var error))
                throw new InvalidOperationException(error);
            sc.Overrides.Transpilers = new[] { bad! };
            sc.Install();
            var m = sc.Modules();
            sc.Equal(2, m.Count, "start and the host error line only: " + string.Join(" | ", m));
            sc.One(m, "^host error: ArgumentException: transpilers\\.tsv slot 9: part 99-Nope is no module folder$", "the host error line");
            sc.Equal(0, World.CreateOrder.Count, "no module runs");
            ModuleHost.Frame(0.016);
            sc.Equal(0, World.FrameOrder.Count, "Frame stays a no-op");
        }

        private static void HookHubMisuse(Sc sc)
        {
            // a host-side misuse: row 29 commits its own transaction early and opens another module's
            World.PlanFor(29).AfterInit = e =>
            {
                HookHub.Commit(ModuleId.ReviveCost);
                HookHub.Begin(ModuleId.Diag);
            };
            sc.Install();
            ExpectTerminals(sc, Defaults(new Dictionary<int, string>
            {
                [29] = Failed(29, "HookHub\\.Commit\\(ReviveCost\\) without its open transaction", "rollback complete \\(1/1 steps\\)"),
                [30] = "^CoopTransitionGate 0\\.2\\.0-alpha failed: host error: HookHub\\.Begin\\(TransitionGate\\) while the transaction of Diag is open$",
                [31] = "^CoopGuide " + Ver(31) + " failed: host error: HookHub\\.Begin\\(CoopGuide\\) while the transaction of Diag is open$",
            }));
            ExpectSummary(sc, Sum(failed: new[] { 29, 30, 31 }));
            sc.True(Patched(Targets.Of(16), World.OwnerOf(16)), "row 16's Initialize patch is on before game init");
            ModuleHost.GameInit();
            // M1 B3 fixes round 2 (verifier finding "HookHub.Begin throws at game init: Failed but keeps its Initialize
            // patches"): the failure rolls the module back (its committed journal) and runs AfterRollback, as every other one
            sc.One(sc.Modules(), "^CoopShrineDeathFix failed at game init: host error: HookHub\\.Begin\\(ShrineDeath\\) while the transaction of Diag is open; rollback complete \\(1/1 steps\\)$", "a HookHub failure fails the module, never the host, and rolls it back");
            sc.Equal(ModuleState.Failed, State(16), "row 16 Failed");
            sc.True(!Patched(Targets.Of(16)), "a Failed module keeps no patch: its Initialize patch on T16 is rolled back");
            sc.Seq(new[] { 29, 16 }, World.AfterRollbackOrder, "AfterRollback: row 29 at install, row 16 at game init");
        }

        private static void GateSink(Sc sc)
        {
            var lobby = new FaultGate("LobbyCap", FaultPolicies.Standard) { Sink = l => sc.GateLines.Add("gate:" + l) };
            for (int i = 0; i < 9; i++)
                lobby.Fail(new InvalidOperationException("boom " + i));
            var part = new FaultGate("PartGate", FaultPolicies.PartyHud) { Sink = l => sc.GateLines.Add("gate:" + l) };
            part.Fail("hook", new InvalidOperationException("bang"));
            var g = sc.GateLines;
            sc.Seq(new[]
            {
                "gate:LobbyCap fault: boom 0", "gate:LobbyCap fault; part switched off for this session: boom 7", "gate:LobbyCap fault; part switched off for this session: boom 8",
                "gate:PartGate hook fault: bang", "gate:PartGate hook switched off for this session after 1 faults",
            }, g, "the part-form gate lines");
        }

        // ------------------------------------------------------------ M1 B3 fixes round 1 (verifier findings)
        /// <summary>A FaultGate the module builds in its Create (a field initializer or constructor of its entry) belongs to
        /// it: Create runs inside FaultGate.EnterModule as Initialize does (gap G2-B3-2).</summary>
        private static void GateInCreate(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = "CoopDiag@gate:create";
            World.PlanFor(3).Create = ctx => { World.Bag["gate"] = new FaultGate("create", FaultPolicies.Standard); return StubEntry.Create(ctx); };
            sc.Install();
            ExpectTerminals(sc, Defaults());
            var gate = (FaultGate)World.Bag["gate"];
            sc.Equal(3, gate.Module, "a gate built during Create belongs to its module");
            bool threw = false;
            try { gate.Ok(); } catch (InvalidOperationException) { threw = true; }
            sc.True(threw, "TC_QA_FAULT=CoopDiag@gate:create reaches the gate built in Create");
            sc.None(sc.Modules(), " was built outside every module call ", "no unattributed-gate note");
        }

        /// <summary>The deferred module's own OnGameInit delivers game init again: ignored, the module installs once.</summary>
        private static void GameInitReentrant(Sc sc)
        {
            World.PlanFor(16).GameInit = e => ModuleHost.GameInit();
            sc.Install();
            ModuleHost.GameInit();
            var m = sc.Modules();
            sc.One(m, "^game init: deferred=1$", "one delivery line");
            sc.One(m, "^game init again: ignored$", "the nested delivery is ignored");
            sc.One(m, "^CoopShrineDeathFix installed at game init in \\d+ ms: harmony=2 transpilers=0 hooks=0 adopted=0$", "installed once");
            sc.None(m, " failed at game init: ", "no game-init failure");
            sc.Seq(new[] { 16 }, World.GameInitOrder, "OnGameInit once");
            sc.Equal(ModuleState.Installed, State(16), "state Installed");
        }

        /// <summary>At game init the deferred module patches outside HookHub and then throws: the game-init transaction is
        /// still committed (adoption), so the adopted patch is rolled back with the rest of the module.</summary>
        private static void GameInitAdoptThenThrow(Sc sc)
        {
            // Only row 18 owns direct patches. Defer that stub for this test so the real
            // game-init transaction reopens its journal. Run it alone to keep G16 unshared.
            var table = sc.Table().ToArray();
            var row = ModuleTable.Row(ModuleId.SteamInvite);
            table[row.Number - 1] = new ModuleRow(row.Id, row.Version, ModuleEvents.GameInit, row.WireRelevant, ctx =>
            {
                var entry = new StubEntry(ctx);
                return new ModuleInstance(entry, entry.Initialize, gameInit: entry.OnGameInit);
            });
            World.PlanFor(18).GameInit = e =>
            {
                DirectPrefix();
                throw new InvalidOperationException("stub game init failed after a direct patch");
            };
            sc.Install(table, 18);
            sc.True(Patched(Targets.Of(18)) && !Patched(Targets.Named("Direct")), "only the Initialize patch is installed before game init");
            ModuleHost.GameInit();
            sc.One(sc.Hub(), AdoptedPrefix, "adopted at the game-init commit");
            sc.One(sc.Modules(), "^CoopSteamInviteFix failed at game init: stub game init failed after a direct patch; rollback complete \\(3/3 steps\\)$", "the Initialize patch, the game-init patch and the adopted patch");
            sc.True(!Patched(Targets.Named("Direct")) && !Patched(Targets.Named("G16")) && !Patched(Targets.Of(18)), "everything of row 18 undone");
        }

        /// <summary>Add, add, remove of one handler: Remove undoes one subscription (the last added), and the module's
        /// rollback undoes the other.</summary>
        private static void RemoveTwiceAdded(Sc sc)
        {
            Action h = Handlers.OnDraw;
            World.PlanFor(19).AfterInit = e =>
            {
                HookHub.AddEvent(ModuleId.SyncFixes, Events.DrawEvent, h);
                HookHub.AddEvent(ModuleId.SyncFixes, Events.DrawEvent, h);
                HookHub.Remove(ModuleId.SyncFixes, Events.DrawEvent, h);
                World.Bag["subs"] = Events.DrawSubscribers;
                throw new InvalidOperationException("stub CSF failed after add, add, remove");
            };
            sc.Install();
            sc.Equal(1, (int)World.Bag["subs"], "one subscription after add, add, remove");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Failed(19, "stub CSF failed after add, add, remove", "rollback complete \\(3/3 steps\\)") }));
            sc.Equal(0, Events.DrawSubscribers, "no subscription left after the rollback");
            var states = HookHub.InstallLines().Skip(1).Select(l => l.Split('\t')).Where(c => c[0] == "19" && c[2] == "native").Select(c => c[7]).ToList();
            sc.Seq(new[] { "rolledBack", "undone" }, states, "the first subscription rolled back, the removed one (the last added) undone by the part");
        }

        /// <summary>Row 5 holds a late install under the otherwise adoptable owner during row 18's transaction.
        /// Only the global held set prevents a second claim. Row 18's rollback must leave row 5's patch.</summary>
        private static void ForeignLateDuringTx(Sc sc)
        {
            World.PlanFor(18).AfterInit = e => HookHub.Patch(ModuleId.DownedAnchor, new Harmony(WorkerParentOwner), Targets.Named("X3"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
            sc.Install();
            sc.One(sc.Hub(), "^CoopDownedAnchorFix late prefix " + K(Targets.Named("X3")) + " " + Regex.Escape(WorkerParentOwner) + "::" + MK(typeof(Patches), nameof(Patches.PX)) + "$", "a late record of row 5");
            sc.None(sc.Hub(), " adopted ", "row 18 adopts nothing");
            ExpectTerminals(sc, Defaults());
            var rb = HookHub.Rollback(ModuleId.SteamInvite);
            sc.True(rb.Complete && rb.Steps == 1 && rb.Done == 1, "row 18's rollback holds only its own record: " + rb.Text);
            sc.True(Patched(Targets.Named("X3"), WorkerParentOwner), "row 5's late patch stays");
        }

        /// <summary>A reported transpiler of the module's row installed outside HookHub.Patch during its transaction: its
        /// report decides nothing (early), Commit adopts it and fails the module because the slot was never decided.</summary>
        private static void TranspilerAdoptedUnreported(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 18, "A", "Tr", 2) };
            var p = World.PlanFor(18);
            p.NoDefaultPatch = true;
            p.AfterInit = e => new Harmony(WorkerParentOwner).Patch(Targets.Named("Tr"), transpiler: new HarmonyMethod(typeof(Transpilers).GetMethod(nameof(Transpilers.A))));
            sc.Install();
            var hub = sc.Hub();
            sc.One(hub, "^CoopSteamInviteFix transpiler 1 on " + TrKey + ": early sites=2/2 ok \\(outside its owner's install; not a decision\\)$", "the report outside HookHub.Patch decides nothing");
            sc.One(hub, "^CoopSteamInviteFix adopted transpiler " + TrKey + " " + Regex.Escape(WorkerParentOwner) + "::" + MK(typeof(Transpilers), nameof(Transpilers.A)) + " \\(installed outside HookHub during its transaction\\)$", "the transpiler is adopted");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [18] = Failed(18, "transpiler 1 on " + TrKey + " did not report its count in its install", "rollback complete \\(1/1 steps\\)") }));
            sc.True(!Patched(Targets.Named("Tr")), "the adopted transpiler is rolled back with the module");
        }

        /// <summary>A late transpiler install (Opt after its Commit, as OptHost at IOnGameEndInit) whose count mismatches:
        /// Patch throws, but nothing rolls back after a late install, so the transpiler stays and the module stays Installed
        /// until the part's own catch unpatches by owner (SRC OptHost.cs:195-197; the Opt batch B11 ports that catch).</summary>
        private static void LateMismatch(Sc sc)
        {
            sc.Overrides.Transpilers = new[] { TRow(1, 20, "A", "Tr", 5) };
            sc.Install();
            var opt = World.Entries[20]!;
            string? message = null;
            try { HookHub.Patch(ModuleId.Opt, opt.Harmony, Targets.Named("Tr"), transpiler: HookHub.Transpiler(typeof(Transpilers), nameof(Transpilers.A))); }
            catch (InvalidOperationException e) { message = e.Message; }
            sc.Equal("CoopOpt: transpiler 1 on " + HookHub.TargetKey(Targets.Named("Tr")) + ": sites=2/5 MISMATCH", message, "the late Patch throws the MISMATCH");
            var hub = sc.Hub();
            sc.One(hub, "^CoopOpt transpiler 1 on " + TrKey + ": sites=2/5 MISMATCH$", "the decision line (a late install is the owner's own)");
            sc.One(hub, "^CoopOpt late transpiler " + TrKey + " twincells\\.g10\\.r20::" + MK(typeof(Transpilers), nameof(Transpilers.A)) + "$", "the late line");
            sc.True(Patched(Targets.Named("Tr"), World.OwnerOf(20)), "the transpiler stays on its target (no rollback after a late install)");
            sc.Equal(ModuleState.Installed, State(20), "the module stays Installed");
            HookHub.Unpatch(ModuleId.Opt, opt.Harmony, Targets.Named("Tr"), HarmonyPatchType.All, opt.Harmony.Id);
            sc.True(!Patched(Targets.Named("Tr")), "the part's own Unpatch by owner removes it");
            var rec = HookHub.InstallLines().Skip(1).Select(l => l.Split('\t')).Where(c => c[2] == "transpiler").ToList();
            sc.True(rec.Count == 1 && rec[0][7] == "undone" && rec[0][8] == "late", "its record is late and undone by the part: " + string.Join(" | ", rec.Select(c => string.Join(",", c))));
        }

        // ------------------------------------------------------------ part 20 with its real code (M1 B11a)
        private const BindingFlags OptStatic = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

        private const string CsfHarmonyId = "local.deadcells.syncfixes.1";

        private static FieldInfo OptField(Type t, string name) => t.GetField(name, OptStatic) ?? throw new MissingFieldException(t.Name, name);

        private static bool SameMember(object? a, MemberInfo b) => a is MemberInfo m && m.MetadataToken == b.MetadataToken && m.Module == b.Module;

        /// <summary>M1 B11 fixes round 1 (verifier finding "no offline test checks that OptHost registers its IOnGameEndInit receiver
        /// with DCCM's EventSystem; the Opt scenarios call the receiver directly"): OptHost's end-init receiver is registered with the
        /// real DCCM EventSystem of RefDir exactly once (OptHost.Install: EventSystem.AddReceiver, SRC OptHost.cs:149), with Priority
        /// int.MaxValue (DCCM runs it last, SRC OptHost.cs:158-161), and the end-init is delivered as DCCM delivers it:
        /// EventSystem.BroadcastEvent&lt;IOnGameEndInit&gt; with the flags Default (no direct call of the receiver, so an Install that
        /// never registers it installs nothing here, as in the game). DCCM delivers IOnGameEndInit once per process (a second
        /// BroadcastEvent throws "An event that should only be called once was called multiple times"; VERIFIED in this harness), so
        /// only the first end-init of the child broadcasts (install-once in a full run); a later one reaches the receivers that
        /// FindReceivers returns, through the interface, as the broadcast calls them (an unregistered receiver is not called).</summary>
        private static void BroadcastOptEndInit(Sc sc)
        {
            var recv = OptField(typeof(global::OptHost), "EndInitReceiver").GetValue(null);
            var registered = global::ModCore.Events.EventSystem.FindReceivers<global::ModCore.Events.Interfaces.Game.IOnGameEndInit>().ToList();
            sc.Equal(1, registered.Count(r => ReferenceEquals(r, recv)),
                     "OptHost's end-init receiver is registered with DCCM's EventSystem once (OptHost.Install's EventSystem.AddReceiver; the IOnGameEndInit receivers: [" + string.Join(", ", registered.Select(r => r.GetType().FullName)) + "])");
            sc.Equal(int.MaxValue, recv is global::ModCore.Events.IEventReceiver er ? er.Priority : 0, "OptHost's end-init receiver has Priority int.MaxValue (DCCM runs it last)");
            if (!s_optEndInitBroadcast)
            {
                s_optEndInitBroadcast = true;
                global::ModCore.Events.EventSystem.BroadcastEvent<global::ModCore.Events.Interfaces.Game.IOnGameEndInit>(global::ModCore.Events.EventSystem.ExceptionHandingFlags.Default);
            }
            else
                foreach (var r in registered.Where(r => ReferenceEquals(r, recv)))
                    r.OnGameEndInit();
        }

        /// <summary>True once this child process has broadcast IOnGameEndInit (DCCM allows one broadcast per process).</summary>
        private static bool s_optEndInitBroadcast;

        /// <summary>M1 B11 fixes round 1 (verifier findings "G10 does not check which patch method or reverse source each part-20 late
        /// install uses; only G-PARITY's MANUAL hashes catch a swap" and "the G8-B11-1 reverse-copy check cannot tell A1's two reverse
        /// copies apart"; plants pl03 / s13 and pl04 passed G10 and G-PATCH once rebuilt with -UpdatePatchData). After end-init:
        /// (1) part 20's live Harmony records (kind, target, patch method, owner, priority) are exactly the reviewed SRC pairing below
        /// (SRC OptHost.cs:313-314 and 322-331, OptClient.cs:109, OptMinimap.cs:130-132: a list of the harness, so a swap that the
        /// build data follows still fails) and exactly part 20's build/patch-targets.txt rows of the sub-parts installed here (this
        /// build's data, Harness.BuildPatchTargets; priority -1 is Harmony's Priority.Normal); (2) A1's two reverse records are
        /// IsMobHostileToPlayers -> OptHost::OriginalHostileStub and IsSyncMob -> OptHost::OriginalSyncMobStub (SRC OptHostMobs.cs:77-78),
        /// as patch-targets.txt says, and the delegates OriginalHostile and OriginalSyncMob call their own stubs (the stub's body is the
        /// copy, B11b-10); (3) M1 B11b's check (gap G8-B11-1) runs only when (2) holds: OriginalHostile(null) is IsMobHostileToPlayers(null),
        /// false without a throw (the stub itself throws "reverse patch target"). So a copy of another body never runs here (IsSyncMob
        /// reads the legacy settings storage first, which reaches DCCM's FolderInfo).</summary>
        private static void CheckOptRecords(Sc sc, bool t1, bool client, bool minimap)
        {
            const string ModEntryType = "DeadCellsMultiplayerMod.ModEntry";
            const string RevealType = "DeadCellsMultiplayerMod.MultiplayerModUI.Minimap.Minimapreveal";
            string Key(string type, string name) => HookHub.TargetKey(LegacyMethod(type, name));
            string Row(string kind, string target, string method, string owner, int priority) => kind + " " + target + " " + method + " " + owner + " " + priority.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var want = new List<string>
            {
                Row("prefix", Key(MsType, "IsMobHostileToPlayers"), "OptHost::BeforeHostile", OptHostOwner, Priority.Last),
                Row("prefix", Key(MsType, "IsSyncMob"), "OptHost::BeforeSyncMob", OptHostOwner, Priority.Last),
                Row("postfix", Key(MsType, "IsMobNearAnyRemotePlayer"), "OptHost::AfterNear", OptHostOwner, Priority.First),
                Row("prefix", Key(MsType, "TryActivateHostMobForRemotePlayer"), "OptHost::BeforeActivate", OptHostOwner, Priority.Last),
                Row("postfix", Key(MsType, "TryActivateHostMobForRemotePlayer"), "OptHost::AfterActivate", OptHostOwner, Priority.First),
                Row("transpiler", Key(MsType, "IsAcquirablePlayerCombatTargetForMob"), "OptHost::TranspileAcquirable", OptHostOwner, Priority.Normal),
            };
            if (t1)
            {
                want.Add(Row("prefix", Key(MsType, "IsEntityOnCurrentCombatIdentity"), "OptHost::BeforeIdentity", OptHostOwner, Priority.Last));
                want.Add(Row("postfix", Key(MsType, "IsEntityOnCurrentCombatIdentity"), "OptHost::AfterIdentity", OptHostOwner, Priority.First));
            }

            if (client)
            {
                want.Add(Row("prefix", Key(MsType, "Hook_Mob_preUpdate"), "OptClient::BeforePreUpdate", OptClientOwner, Priority.Last));
                want.Add(Row("finalizer", Key(MsType, "Hook_Mob_preUpdate"), "OptClient::AfterPreUpdate", OptClientOwner, Priority.Normal));
            }

            if (minimap)
            {
                want.Add(Row("prefix", Key(ModEntryType, "Hook_MiniMap_track"), "OptMinimap::BeforeTrack", OptMinimapOwner, Priority.First));
                want.Add(Row("prefix", Key(RevealType, "Hook_MiniMap_postUpdate"), "OptMinimap::BeforePostUpdate", OptMinimapOwner, Priority.Last));
            }

            want.Sort(StringComparer.Ordinal);
            var live = new List<string>();
            foreach (var m in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null)
                    continue;
                foreach (var (kind, ps) in new[] { ("prefix", info.Prefixes), ("postfix", info.Postfixes), ("transpiler", info.Transpilers), ("finalizer", info.Finalizers), ("ilmanipulator", info.ILManipulators) })
                    foreach (var p in ps.Where(p => OptOwners.Contains(p.owner)))
                        live.Add(Row(kind, HookHub.TargetKey(m), HookHub.MethodKey(p.PatchMethod), p.owner, p.priority));
            }

            live.Sort(StringComparer.Ordinal);
            sc.Seq(want, live, "part 20's Harmony records (kind target method owner priority) are the reviewed SRC pairing (OptHost.cs:313-314, 322-331; OptClient.cs:109; OptMinimap.cs:130-132)");
            var pt = BuildPatchTargets(out var ptWhy);
            sc.True(pt != null, "build/patch-targets.txt is this build's data: " + ptWhy);
            var sites = new HashSet<string>(StringComparer.Ordinal) { "OptHost::Install" };
            if (client)
                sites.Add("OptClient::Install");
            if (minimap)
                sites.Add("OptMinimap::Install");
            int Prio(string col) => int.TryParse(col, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int n) ? (n == -1 ? Priority.Normal : n) : int.MinValue;
            var rows20 = (pt ?? new List<string[]>()).Where(c => c.Length == 9 && c[0] == "20-Opt").ToList();
            var data = rows20.Where(c => c[1] != "reverse" && sites.Contains(c[8]) && (t1 || c[2] != Key(MsType, "IsEntityOnCurrentCombatIdentity")))
                             .Select(c => Row(c[1], c[2], c[3], c[4], Prio(c[5]))).OrderBy(x => x, StringComparer.Ordinal).ToList();
            sc.Seq(data, live, "part 20's Harmony records are its build/patch-targets.txt rows (the installed sub-parts; priority -1 = Priority.Normal)");
            // (2) the reverse copies
            var wantRev = new[] { Key(MsType, "IsMobHostileToPlayers") + " -> OptHost::OriginalHostileStub", Key(MsType, "IsSyncMob") + " -> OptHost::OriginalSyncMobStub" }.OrderBy(x => x, StringComparer.Ordinal).ToList();
            var rev = HookHub.InstallLines().Skip(1).Select(l => l.Split('\t')).Where(c => c.Length >= 6 && c[0] == "20" && c[2] == "reverse").Select(c => c[4] + " -> " + c[5]).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var dataRev = rows20.Where(c => c[1] == "reverse").Select(c => c[2] + " -> " + c[3]).OrderBy(x => x, StringComparer.Ordinal).ToList();
            sc.Seq(wantRev, rev, "A1's reverse records pair each source with its own stub (SRC OptHostMobs.cs:77-78)");
            sc.Seq(dataRev, rev, "A1's reverse records are part 20's build/patch-targets.txt reverse rows");
            var host = typeof(global::OptHost);
            string Calls(string field) => OptField(host, field).GetValue(null) is Delegate d ? d.Method.DeclaringType?.Name + "::" + d.Method.Name : "no delegate";
            string hostileCalls = Calls("OriginalHostile"), syncCalls = Calls("OriginalSyncMob");
            sc.Equal("OptHost::OriginalHostileStub", hostileCalls, "OptHost.OriginalHostile calls the stub IsMobHostileToPlayers was copied into");
            sc.Equal("OptHost::OriginalSyncMobStub", syncCalls, "OptHost.OriginalSyncMob calls the stub IsSyncMob was copied into");
            // (3) M1 B11b (gap G8-B11-1, part 20's ReversePatch site), only on the reviewed pairing
            string copyRan;
            if (!rev.SequenceEqual(wantRev) || hostileCalls != "OptHost::OriginalHostileStub")
                copyRan = "not run: A1's reverse pairing is not the reviewed one";
            else
            {
                try { copyRan = (OptField(host, "OriginalHostile").GetValue(null) as Delegate)?.DynamicInvoke(new object?[] { null }) is false ? "false" : "not false"; }
                catch (TargetInvocationException e) { copyRan = e.InnerException?.GetType().Name + ": " + e.InnerException?.Message; }
            }

            sc.Equal("false", copyRan, "A1's reverse copy of IsMobHostileToPlayers runs the original body (null mob: false), not OriginalHostileStub's throw");
        }

        /// <summary>M1 B11a: OptHost, OptClient and OptMinimap keep their install state in statics (one bind and one end-init
        /// install per process, as in Alpha2), and install-once binds and installs them first in this child process. The B11a
        /// scenarios start and end with this reset of the state that gates a second install (test side only; no part code
        /// changes): the three timers disposed, OptHost's end-init receiver taken out of DCCM's EventSystem (Install adds it
        /// again), the bind and attempt flags cleared and the five host items back to their declared values (Installed false,
        /// State off, Reason "not installed"). Everything else is re-bound by the next Install.</summary>
        private static void OptReset()
        {
            var host = typeof(global::OptHost);
            var client = typeof(global::OptClient);
            var minimap = typeof(global::OptMinimap);
            foreach (var (t, name) in new[] { (host, "Ticker"), (client, "_timer"), (minimap, "Ticker") })
            {
                (OptField(t, name).GetValue(null) as System.Threading.Timer)?.Dispose();
                OptField(t, name).SetValue(null, null);
            }

            global::ModCore.Events.EventSystem.RemoveReceiver((global::ModCore.Events.IEventReceiver)OptField(host, "EndInitReceiver").GetValue(null)!);
            OptField(host, "_bound").SetValue(null, false);
            OptField(host, "_patchAttempted").SetValue(null, false);
            OptField(host, "InstallError").SetValue(null, null);
            OptField(host, "Owner").SetValue(null, null);
            foreach (var id in new[] { "A1", "A3", "T1", "T2", "T3" })
            {
                var item = OptField(host, id).GetValue(null)!;
                item.GetType().GetField("Installed")!.SetValue(item, false);
                item.GetType().GetField("State")!.SetValue(item, global::OptHostRules.StateOff);
                item.GetType().GetField("Reason")!.SetValue(item, "not installed");
            }

            OptField(client, "_attempted").SetValue(null, false);
            OptField(client, "_installed").SetValue(null, false);
            OptField(client, "_path").SetValue(null, null);
            OptField(minimap, "_installed").SetValue(null, false);
        }

        /// <summary>Row 19's stand-in for opt-csf-present: its Initialize installs, through HookHub with CoopSyncFixes' Harmony id,
        /// the two level-identity patches of CSF's Branches sub-feature that Opt knows (SRC CoopSyncFixes.Branches.cs:17-18:
        /// SaltBranchIdentity postfix on ComputeLevelIdentityToken, then MatchTrackedNativeLevel prefix on
        /// DoesLevelMatchCurrentIdentityLocked), the real CoopSyncFixes methods of TwinCells.dll. A frame row, as row 19. (The
        /// real row 19 fails offline at its first native subscription, before its Branches sub-feature.)</summary>
        private static ModuleInstance CsfBranchesStandIn(ModuleContext ctx) =>
            new ModuleInstance(new object(), () =>
            {
                var harmony = new Harmony(CsfHarmonyId);
                HookHub.Patch(ModuleId.SyncFixes, harmony, LegacyMethod(MsType, "ComputeLevelIdentityToken"), postfix: HookHub.Postfix(typeof(global::CoopSyncFixes), "SaltBranchIdentity"));
                HookHub.Patch(ModuleId.SyncFixes, harmony, LegacyMethod(MsType, "DoesLevelMatchCurrentIdentityLocked"), prefix: HookHub.Prefix(typeof(global::CoopSyncFixes), "MatchTrackedNativeLevel"));
            }, frame: _ => { });

        /// <summary>M1 B11a (engineering review B11pre-14; migration design 2.3 R11-R13): part 20's real code with CoopSyncFixes present.
        /// Row 19 is the stand-in above (Installed, so ModuleHost.Present(SyncFixes)), row 20 the real CoopOpt with OptMinimap
        /// switched off by its inner switch. R11: OptHost's typed lookup finds CoopSyncFixes, so T1 binds (install-once cannot show
        /// it: the real row 19 fails offline before row 20 installs). R12: the three owner members are the typed CoopSyncFixes
        /// methods. R13: OptClient's guard accepts CSF's prefix on its LevelMatch target by method identity (its fast path is on),
        /// and OptClient.PatchName gives "(unpinned body)" for a method of the same name in another type. At end-init T1's prefix
        /// (Last) and postfix (First) are late installs beside A1, A3 and the transpiler, and T1's patch check and OptHost.Foreign
        /// accept CSF's two patches by identity.</summary>
        private static void OptCsfPresent(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            OptReset();
            var saved = Environment.GetEnvironmentVariable("COOP_OPT_MINIMAP_DISABLE");
            try
            {
                // OptCore.Off reads the process environment (SRC OptCore.cs:35); restored in the finally
                Environment.SetEnvironmentVariable("COOP_OPT_MINIMAP_DISABLE", "1");
                ModuleHost.ReadBuildData(ReadDllResource, out var rows, out var layout, out var missing);
                sc.True(missing.Count == 0, "TwinCells.dll carries its build data: missing [" + string.Join(", ", missing) + "]");
                sc.Overrides.Transpilers = rows;
                sc.Overrides.Layout = layout;
                sc.Install(ModuleTable.Rows.Select(r => r.Id == ModuleId.SyncFixes ? r.WithCreate(CsfBranchesStandIn) : r).ToList(), 19, 20);
                ExpectTerminals(sc, new Dictionary<int, string> { [19] = Installed(19, harmony: 2), [20] = Installed(20, harmony: 2) });
                ExpectSummary(sc, Summary(2, 0, 0, 0, 0, 4));
                sc.True(ModuleHost.Present(ModuleId.SyncFixes), "row 19 (the stand-in) is Present when row 20 installs");
                var csf = typeof(global::CoopSyncFixes);
                var prefix = csf.GetMethods(OptStatic).Single(m => m.Name == "MatchTrackedNativeLevel");
                var field = csf.GetMethods(OptStatic).Single(m => m.Name == "Field" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
                var salt = csf.GetMethods(OptStatic).Single(m => m.Name == "SaltBranchIdentity");
                var levelMatch = LegacyMethod(MsType, "DoesLevelMatchCurrentIdentityLocked");
                var token = LegacyMethod(MsType, "ComputeLevelIdentityToken");
                sc.Seq(new[] { CsfHarmonyId }, OwnersOn(levelMatch, "prefix"), "CoopSyncFixes' prefix on DoesLevelMatchCurrentIdentityLocked");
                sc.Seq(new[] { CsfHarmonyId }, OwnersOn(token, "postfix"), "CoopSyncFixes' postfix on ComputeLevelIdentityToken");
                var host = typeof(global::OptHost);
                object? H(string name) => OptField(host, name).GetValue(null);
                sc.True(SameMember(H("OwnerPrefix"), prefix) && SameMember(H("OwnerField"), field) && SameMember(H("OwnerSalt"), salt) && H("OwnerError") == null,
                        "R11/R12: OptHost found CoopSyncFixes (Present, typed) and its three owner members are the CoopSyncFixes methods MatchTrackedNativeLevel, Field and SaltBranchIdentity (error: " + H("OwnerError") + ")");
                bool ItemInstalled(object it) => (bool)it.GetType().GetField("Installed")!.GetValue(it)!;
                string ItemReason(object it) => (string)it.GetType().GetField("Reason")!.GetValue(it)!;
                int ItemState(object it) => (int)it.GetType().GetField("State")!.GetValue(it)!;
                foreach (var id in new[] { "A1", "A3", "T1", "T2", "T3" })
                    sc.True(ItemInstalled(H(id)!) && ItemReason(H(id)!) == "bound, patched at game end-init", "host " + id + " bound (T1 too: CoopSyncFixes is present): " + ItemReason(H(id)!));
                var t1Guard = H("T1Guard");
                int t1Size = t1Guard == null ? -1 : ((Array)t1Guard.GetType().GetField("Methods")!.GetValue(t1Guard)!).Length;
                sc.True(t1Size > 0 && t1Size <= 4096, "T1's guard (IsEntityOnCurrentCombatIdentity, CSF's prefix and Field, the _level getter) has " + t1Size + " methods");
                sc.True(global::OptClient.FastPathOn, "R13: OptClient's guard accepted CoopSyncFixes' MatchTrackedNativeLevel prefix on DoesLevelMatchCurrentIdentityLocked by method identity (fast path on; off reason: " + global::OptClient.SwitchOffReason + ")");
                var patchName = typeof(global::OptClient).GetMethod("PatchName", OptStatic)!;
                string Name(Patch p) => (string)patchName.Invoke(null, new object[] { p })!;
                Patch Made(MethodInfo m, string owner) => new Patch(m, 0, owner, Priority.Normal, Array.Empty<string>(), Array.Empty<string>(), false);
                var standIn = typeof(OptStandIn).GetMethod(nameof(OptStandIn.MatchTrackedNativeLevel))!;
                sc.Equal("MatchTrackedNativeLevel", Name(Harmony.GetPatchInfo(levelMatch)!.Prefixes.Single(p => p.owner == CsfHarmonyId)), "R13: CoopSyncFixes' installed prefix is named plainly (accepted)");
                sc.Equal("MatchTrackedNativeLevel(unpinned body)", Name(Made(standIn, CsfHarmonyId)), "R13: a method of the same name in another type, with CSF's owner id, is not CSF's (identity, not the name)");
                sc.Equal("MatchTrackedNativeLevel", Name(Made(standIn, "another.owner")), "R13: another owner's method keeps its plain name (SRC's early return)");
                sc.Equal("SaltBranchIdentity", Name(Made(salt, CsfHarmonyId)), "R13: CoopSyncFixes' other method keeps its plain name (SRC's early return)");
                sc.True(!OwnerPatched(OptHostOwner), "OptHost patched nothing at Initialize");
                BroadcastOptEndInit(sc);
                foreach (var id in new[] { "A1", "A3", "T1", "T2", "T3" })
                    sc.True(ItemInstalled(H(id)!) && ItemState(H(id)!) == global::OptHostRules.StateWaiting, "host " + id + " installed at end-init, waiting to arm: " + ItemReason(H(id)!));
                var identity = LegacyMethod(MsType, "IsEntityOnCurrentCombatIdentity");
                sc.Seq(new[] { OptHostOwner }, OwnersOn(identity, "prefix"), "T1's prefix on IsEntityOnCurrentCombatIdentity");
                sc.Seq(new[] { OptHostOwner }, OwnersOn(identity, "postfix"), "T1's postfix on IsEntityOnCurrentCombatIdentity");
                var idInfo = Harmony.GetPatchInfo(identity);
                sc.True(idInfo != null && idInfo.Prefixes.Count == 1 && idInfo.Prefixes[0].priority == Priority.Last && idInfo.Postfixes.Count == 1 && idInfo.Postfixes[0].priority == Priority.First,
                        "T1: prefix Last, postfix First (SRC OptHost.cs:313-314)");
                sc.One(sc.Hub(), "^" + P(20) + " transpiler 12 on DeadCellsMultiplayerMod\\.Mobs\\.MobsSynchronization\\.MobsSynchronization::IsAcquirablePlayerCombatTargetForMob\\(dc\\.en\\.Mob,dc\\.Entity,System\\.Boolean\\): sites=2/2 ok$",
                       "the transpiler decides found 2 in its late install (slot 12)");
                var late = sc.Hub().Where(l => l.StartsWith(Part(20) + " late ", O)).ToList();
                sc.Equal(8, late.Count, "eight late lines (A1 2, A3 3, T1 2, the transpiler 1): " + string.Join(" | ", late.Take(3)));
                var l20 = HookHub.InstallLines().Where(l => l.StartsWith("20\t", O)).ToList();
                sc.Equal(10, l20.Count(l => l.EndsWith("\tlate", O)), "ten install-list rows of part 20 flagged late (the eight Harmony records and A1's two reverse records)");
                // M1 B11 fixes round 1: T1's two records too (OptMinimap is switched off here)
                CheckOptRecords(sc, t1: true, client: true, minimap: false);
                var checkT1 = host.GetMethod("CheckT1", OptStatic)!;
                sc.Equal<string?>(null, (string?)checkT1.Invoke(null, null), "T1's patch check accepts CoopSyncFixes' prefix on DoesLevelMatchCurrentIdentityLocked (owner, name and method identity) and finds no foreign patch in its guard");
                var foreign = host.GetMethod("Foreign", OptStatic, null, new[] { typeof(MethodBase) }, null)!;
                sc.Equal<string?>(null, (string?)foreign.Invoke(null, new object[] { levelMatch }), "OptHost.Foreign: CoopSyncFixes' prefix is the allowed patch on DoesLevelMatchCurrentIdentityLocked");
                sc.Equal<string?>(null, (string?)foreign.Invoke(null, new object[] { token }), "OptHost.Foreign: CoopSyncFixes' postfix is the allowed patch on ComputeLevelIdentityToken");
                var rb20 = HookHub.Rollback(ModuleId.Opt);
                sc.True(rb20.Complete && rb20.Steps == rb20.Done && rb20.Steps >= 10, "part 20 rolls back: " + rb20.Text);
                var rb19 = HookHub.Rollback(ModuleId.SyncFixes);
                sc.True(rb19.Complete && rb19.Steps == 2 && rb19.Done == 2, "row 19's stand-in rolls back its two patches: " + rb19.Text);
                sc.True(OptOwners.All(o => !OwnerPatched(o)) && !OwnerPatched(CsfHarmonyId), "no patch of rows 19 and 20 left");
            }
            finally
            {
                Environment.SetEnvironmentVariable("COOP_OPT_MINIMAP_DISABLE", saved);
                OptReset();
            }
        }

        /// <summary>M1 B11a (gap G3-B11-1; late-mismatch above on stubs): OptHost's own end-init install with its transpiler's
        /// expected count wrong (build/transpilers.tsv slot 12 says 3 here, the transpiler finds 2). HookHub.Patch throws the
        /// MISMATCH (a late install decides in its owner's own call and rolls nothing back, D-M1-22); OptHost's catch (SRC
        /// OptHost.cs:195-201, ported through HookHub.Unpatch(ModuleId.Opt, harmony, target, HarmonyPatchType.All, Id)) then
        /// removes every patch it had made by its owner: no OptHost patch is left, every Harmony record of part 20 is late and
        /// undone, every host item is off with the MISMATCH as its reason, and the module stays Installed. Row 20 alone
        /// (CoopSyncFixes is not Present, so T1 does not bind), OptClient and OptMinimap switched off by their inner switches.</summary>
        private static void OptLateMismatch(Sc sc)
        {
            const StringComparison O = StringComparison.Ordinal;
            OptReset();
            var names = new[] { "COOP_OPT_CLIENT_DISABLE", "COOP_OPT_MINIMAP_DISABLE" };
            var saved = names.ToDictionary(n => n, n => Environment.GetEnvironmentVariable(n));
            try
            {
                foreach (var n in names)
                    Environment.SetEnvironmentVariable(n, "1");
                ModuleHost.ReadBuildData(ReadDllResource, out var rows, out var layout, out var missing);
                sc.True(missing.Count == 0, "TwinCells.dll carries its build data: missing [" + string.Join(", ", missing) + "]");
                var c12 = ReadDllResource(ModuleHost.TranspilersResource)!.Single(l => l.StartsWith("12\t", O)).Split('\t');
                sc.Equal("2", c12[4], "build/transpilers.tsv slot 12 expects 2 (found 2: 1 + 1)");
                c12[4] = "3";
                if (!TranspilerRow.TryParse(string.Join("\t", c12), out var wrong, out var error))
                    throw new InvalidOperationException("slot 12 row: " + error);
                sc.Overrides.Transpilers = rows.Select(r => r.Slot == 12 ? wrong! : r).ToList();
                sc.Overrides.Layout = layout;
                sc.Install(ModuleTable.Rows, 20);
                ExpectTerminals(sc, new Dictionary<int, string> { [20] = Installed(20, harmony: 0) });
                ExpectSummary(sc, Summary(1, 0, 0, 0, 0, 0));
                var host = typeof(global::OptHost);
                object? H(string name) => OptField(host, name).GetValue(null);
                BroadcastOptEndInit(sc);
                var acquirable = LegacyMethod(MsType, "IsAcquirablePlayerCombatTargetForMob");
                string message = "CoopOpt: transpiler 12 on " + HookHub.TargetKey(acquirable) + ": sites=2/3 MISMATCH";
                sc.One(sc.Hub(), "^" + P(20) + " transpiler 12 on " + Regex.Escape(HookHub.TargetKey(acquirable)) + ": sites=2/3 MISMATCH$", "the late decision of slot 12 (found 2, the table says 3)");
                sc.Equal(message, (string?)H("InstallError"), "OptHost's install error is HookHub's MISMATCH");
                foreach (var id in new[] { "A1", "A3", "T1", "T2", "T3" })
                {
                    var it = H(id)!;
                    bool inst = (bool)it.GetType().GetField("Installed")!.GetValue(it)!;
                    int state = (int)it.GetType().GetField("State")!.GetValue(it)!;
                    string reason = (string)it.GetType().GetField("Reason")!.GetValue(it)!;
                    sc.True(!inst && state == global::OptHostRules.StateOff && reason == "not installed: " + message, "host " + id + " is off after the failed install: " + reason);
                }

                var targets = new[] { "IsMobHostileToPlayers", "IsSyncMob", "IsMobNearAnyRemotePlayer", "TryActivateHostMobForRemotePlayer", "IsAcquirablePlayerCombatTargetForMob", "IsEntityOnCurrentCombatIdentity" }.Select(x => LegacyMethod(MsType, x)).ToList();
                sc.True(!OwnerPatched(OptHostOwner) && targets.All(t => !Patched(t)), "OptHost's catch unpatched every target by its owner through HookHub.Unpatch: nothing is left");
                var rec = HookHub.InstallLines().Where(l => l.StartsWith("20\t", O)).Select(l => l.Split('\t')).Where(c => c[2] != "reverse").ToList();
                sc.True(rec.Count == 6 && rec.All(c => c[7] == "undone" && c[8] == "late"),
                        "part 20's six Harmony records (A1 2, A3 3, the transpiler 1) are late and undone by the part: " + string.Join(" | ", rec.Select(c => c[2] + "," + c[7] + "," + c[8])));
                sc.Equal(ModuleState.Installed, State(20), "the module stays Installed (a late failure is the part's own)");
                var rb20 = HookHub.Rollback(ModuleId.Opt);
                sc.True(rb20.Complete, "part 20's rollback has nothing left to undo: " + rb20.Text);
            }
            finally
            {
                foreach (var kv in saved)
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                OptReset();
            }
        }

        /// <summary>M1 B11a: with part 20 built the code table has no unbuilt row (install-once: notBuilt=0), so this scenario
        /// keeps ModuleHost's not-built path and its grammar row modules.not-built covered (log-grammar requires every g10 row):
        /// the stub table with row 20's Create removed prints "CoopOpt not built" in table order, the row is NotBuilt and not
        /// Present, and the summary counts notBuilt=1.</summary>
        private static void NotBuiltRow(Sc sc)
        {
            sc.Install(sc.Table().Select(r => r.Number == 20 ? r.WithCreate(null) : r).ToList());
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [20] = "^" + P(20) + " not built$" }));
            ExpectSummary(sc, Summary(29, 1, 0, 0, 1, 30));
            sc.Equal(ModuleState.NotBuilt, State(20), "row 20 is NotBuilt");
            sc.True(!ModuleHost.Present(ModuleId.Opt), "a NotBuilt row is not Present");
            sc.True(!Patched(Targets.Of(20)), "nothing installed for row 20");
            sc.True(Enumerable.Range(1, ModuleTable.Count).Where(k => k != 20).All(k => Patched(Targets.Of(k), World.OwnerOf(k))), "every other stub row keeps its patch");
        }

        /// <summary>M1 B12a (gap G11-B12-7 of offline verification): ModuleHost pre-pass rule 3 (src/Platform/ModuleHost.cs header:
        /// a switched-off row is Off before it is NotBuilt) lost its subject when B10 and B11 built rows 19 and 20. The same table as
        /// not-built-row (row 20's Create removed) with TC_OPT_DISABLE=1: the row is Off, never NotBuilt ("CoopOpt switched off by
        /// TC_OPT_DISABLE", summary off=1 notBuilt=0), not Present and never created.</summary>
        private static void NotBuiltRowSwitchedOff(Sc sc)
        {
            sc.Env["TC_OPT_DISABLE"] = "1";
            var withoutCreate20 = sc.Table().Select(r => r.Number == 20 ? r.WithCreate(null) : r).ToList();// (not not-built-row's line: Test-GateNegatives anchors a seed on it)
            sc.Install(withoutCreate20);
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [20] = Off(20, "TC_OPT_DISABLE", null) }));
            ExpectSummary(sc, Summary(29, 1, 1, 0, 0, 30));
            sc.Equal(ModuleState.Off, State(20), "row 20 is Off (the switch is read before the missing Create)");
            sc.True(!ModuleHost.Present(ModuleId.Opt), "an Off row is not Present");
            sc.True(!World.CreateOrder.Contains(20), "an Off row is never created");
            sc.True(!Patched(Targets.Of(20)), "nothing installed for row 20");
        }

        /// <summary>M1 B11b (gap G10-B11-1 of offline verification): CoopSyncFixes' two M1 members that no other offline test
        /// could fail on. (1) IRollbackAware.AfterRollback (CoopSyncFixes.cs:26; migration design 1.4 item 5, SRC pack/CsfRollback.cs's
        /// step "reset RepairInitializationComplete"): install-once's check after the real rollback holds whatever AfterRollback
        /// does, because offline Initialize sets the flag false on its first line and fails before the end; here the flag is set
        /// true through its private setter (test-side reflection) and the real hook, called through the interface as ModuleHost
        /// calls it (ModuleHost's one call after a rollback is the stub scenarios' AfterRollback order), turns it false; false
        /// stays false. (2) TryGetClientTicket (CoopSyncFixes.WireEpoch.cs:42, the accessor part 17 reads typed, migration design 2.3
        /// R1): on a NetNode with no WireStates entry (false, null, false); with an entry the ticket and the open flag as stored:
        /// a closed wire (true, its ticket, false), an open one (true, its ticket, true), no ticket (true, null, false). The
        /// entries are added to and removed from CSF's ConditionalWeakTable by reflection; the NetNode is an uninitialized
        /// instance (no constructor runs, nothing connects).</summary>
        private static void CsfRollbackTicket(Sc sc)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var csf = typeof(global::CoopSyncFixes);
            var setter = csf.GetProperty(nameof(global::CoopSyncFixes.RepairInitializationComplete), F)!.GetSetMethod(true)!;
            bool saved = global::CoopSyncFixes.RepairInitializationComplete;
            var entry = (IRollbackAware)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(csf);
            try
            {
                setter.Invoke(null, new object[] { true });
                sc.True(global::CoopSyncFixes.RepairInitializationComplete, "RepairInitializationComplete is true after its private setter (the state after a complete Initialize)");
                entry.AfterRollback();
                sc.True(!global::CoopSyncFixes.RepairInitializationComplete, "IRollbackAware.AfterRollback resets RepairInitializationComplete from true to false (SRC CsfRollback's reset step)");
                entry.AfterRollback();
                sc.True(!global::CoopSyncFixes.RepairInitializationComplete, "AfterRollback leaves a false RepairInitializationComplete false");
            }
            finally
            {
                setter.Invoke(null, new object[] { saved });
            }

            var table = csf.GetField("WireStates", F)!.GetValue(null)!;
            var stateType = csf.GetNestedType("WireState", BindingFlags.NonPublic)!;
            var ticketType = csf.GetNestedType("WireTicket", BindingFlags.NonPublic)!;
            var add = table.GetType().GetMethod("Add", new[] { typeof(NetNode), stateType })!;
            var remove = table.GetType().GetMethod("Remove", new[] { typeof(NetNode) })!;
            var net = (NetNode)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
            bool found = global::CoopSyncFixes.TryGetClientTicket(net, out var ticket, out var open);
            sc.True(!found && ticket == null && !open, "TryGetClientTicket on a NetNode without a WireStates entry: (false, null, false), got (" + found + ", " + (ticket ?? "null") + ", " + open + ")");
            var issued = ticketType.GetConstructor(F, null, new[] { typeof(string), typeof(long), typeof(int), typeof(int), typeof(string) }, null)!.Invoke(new object[] { "run", 7L, 2, 3, "conn" });
            foreach (var (withTicket, isOpen) in new[] { (true, false), (true, true), (false, false) })
            {
                var state = Activator.CreateInstance(stateType, true)!;
                stateType.GetField("ClientTicket", F)!.SetValue(state, withTicket ? issued : null);
                stateType.GetField("ClientOpen", F)!.SetValue(state, isOpen);
                add.Invoke(table, new[] { net, state });
                try
                {
                    found = global::CoopSyncFixes.TryGetClientTicket(net, out ticket, out open);
                    sc.True(found && ReferenceEquals(ticket, withTicket ? issued : null) && open == isOpen,
                            "TryGetClientTicket with an entry (ticket " + (withTicket ? "set" : "none") + ", " + (isOpen ? "open" : "closed") + "): (true, the stored ticket, " + isOpen + "), got (" + found + ", " +
                            (ticket == null ? "null" : ReferenceEquals(ticket, issued) ? "the stored ticket" : "another object") + ", " + open + ")");
                }
                finally
                {
                    remove.Invoke(table, new object[] { net });
                }
            }

            found = global::CoopSyncFixes.TryGetClientTicket(net, out ticket, out open);
            sc.True(!found && ticket == null && !open, "after the entry is removed: (false, null, false) again");
        }

        /// <summary>TC_QA_FAULT=&lt;Part&gt;@gate:&lt;gate&gt; reaches only a gate the part builds inside a module call; a gate with
        /// that owner built outside every module call is not armed, and one note says so (once per arming).</summary>
        private static void QaGateUnattributed(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = "CoopComboFix@gate:lazy";
            World.PlanFor(24).AfterInit = e => e.Gate = new FaultGate("lazy", FaultPolicies.Standard);
            sc.Install();
            var inModule = World.Entries[24]!.Gate!;
            var other = new FaultGate("other", FaultPolicies.Standard);
            var lazy = new FaultGate("lazy", FaultPolicies.Standard);
            var lazy2 = new FaultGate("lazy", FaultPolicies.Standard);
            int previous = FaultGate.EnterModule(9);
            FaultGate otherModule;
            try { otherModule = new FaultGate("lazy", FaultPolicies.Standard); }
            finally { FaultGate.ExitModule(previous); }
            var notes = sc.Modules().Where(l => l.Contains(" was built outside every module call ")).ToList();
            sc.Seq(new[] { "TC_QA_FAULT=CoopComboFix@gate:lazy: gate lazy was built outside every module call and is not armed" }, notes, "one note for the gates of the armed owner built outside every module call");
            sc.True(inModule.Module == 24 && lazy.Module == 0 && lazy2.Module == 0 && otherModule.Module == 9 && other.Module == 0, "attribution: Initialize 24, outside 0, row 9's scope 9");
            bool Throws(FaultGate g) { try { g.Ok(); return false; } catch (InvalidOperationException) { return true; } }
            sc.True(Throws(inModule), "the gate built in Combo's Initialize throws");
            sc.True(!Throws(lazy) && !Throws(lazy2) && !Throws(otherModule) && !Throws(other), "the others do not");
        }

        /// <summary>Q14 (M1 B3 fixes round 1): the real DCCM 35.13.5 EventSystem of the RefDir runs IOnGameInit receivers by
        /// Priority, lowest first (equal priorities in registration order), and with ExceptionHandingFlags.Default, the flags
        /// of ModCore.Modules.Game::Hook_Boot_init1, a receiver that throws ends the broadcast. GameInitReceiver (-1) runs
        /// after DCCM's FsPak (-100) and before a priority-0 ModBase receiver registered earlier that throws
        /// (LocalSaveIsolation, loaded before TwinCells on C), so ModuleHost.GameInit has run when that throw ends the
        /// broadcast.</summary>
        private static void GameInitReceiverOrder(Sc sc)
        {
            sc.Install();
            var order = new List<string>();
            var fsPak = new OrderReceiver("fspak", -100, false, order, sc);
            var lsi = new OrderReceiver("localsaveisolation", 0, true, order, sc);
            var tc = new GameInitReceiver();
            sc.Equal(-1, ((global::ModCore.Events.IEventReceiver)tc).Priority, "GameInitReceiver's priority");
            Exception? thrown = null;
            global::ModCore.Events.EventSystem.AddReceiver(lsi);
            global::ModCore.Events.EventSystem.AddReceiver(tc);
            global::ModCore.Events.EventSystem.AddReceiver(fsPak);
            try
            {
                global::ModCore.Events.EventSystem.BroadcastEvent<global::ModCore.Events.Interfaces.Game.IOnGameInit>(global::ModCore.Events.EventSystem.ExceptionHandingFlags.Default);
            }
            catch (Exception e)
            {
                thrown = e;
                while (thrown is TargetInvocationException && thrown.InnerException != null)
                    thrown = thrown.InnerException;
            }
            finally
            {
                global::ModCore.Events.EventSystem.RemoveReceiver(lsi);
                global::ModCore.Events.EventSystem.RemoveReceiver(tc);
                global::ModCore.Events.EventSystem.RemoveReceiver(fsPak);
            }

            sc.True(thrown is InvalidOperationException && thrown.Message == OrderReceiver.Failure, "the throwing receiver ends the broadcast (flags Default): " + thrown?.GetType().Name + ": " + thrown?.Message);
            sc.Seq(new[] { "fspak:0", "localsaveisolation:1" }, order, "receiver:<game-init lines printed before it>: FsPak before TwinCells, LocalSaveIsolation after it");
            sc.One(sc.Modules(), "^game init: deferred=1$", "TwinCells' receiver delivered game init");
            sc.One(sc.Modules(), "^CoopShrineDeathFix installed at game init in \\d+ ms: harmony=2 transpilers=0 hooks=0 adopted=0$", "the game-init row installed before the throw");
        }

        // ------------------------------------------------------------ M1 B3 fixes round 2 (verifier findings)
        /// <summary>A FaultGate a module builds in its OnFrameUpdate belongs to it, and TC_QA_FAULT=&lt;Part&gt;@gate:&lt;gate&gt;
        /// fires on it (the module scope of ModuleHost.Frame).</summary>
        private static void GateInFrame(Sc sc) => GateInCall(sc, 18, "framegate",
            () => World.PlanFor(18).Frame = (e, k) => { if (k == 1) World.Bag["gate"] = new FaultGate("framegate", FaultPolicies.Standard); },
            () => ModuleHost.Frame(0.016));

        /// <summary>The same for a gate built in OnGameInit (the scope of ModuleHost.InstallAtGameInit).</summary>
        private static void GateInGameInit(Sc sc) => GateInCall(sc, 16, "initgate",
            () => World.PlanFor(16).GameInit = e => World.Bag["gate"] = new FaultGate("initgate", FaultPolicies.Standard),
            () => ModuleHost.GameInit());

        /// <summary>The same for a gate built in IRollbackAware.AfterRollback (the scope of ModuleHost.RollBack).</summary>
        private static void GateInAfterRollback(Sc sc) => GateInCall(sc, 19, "rbgate",
            () =>
            {
                World.PlanFor(19).AfterInit = e => throw new InvalidOperationException("stub CSF failed before its AfterRollback gate");
                World.PlanFor(19).AfterRollback = e => World.Bag["gate"] = new FaultGate("rbgate", FaultPolicies.Standard);
            },
            () => { });

        private static void GateInCall(Sc sc, int row, string owner, Action plan, Action call)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = Part(row) + "@gate:" + owner;
            plan();
            sc.Install();
            call();
            sc.One(sc.Modules(), "^QA armed: TC_QA_FAULT=" + P(row) + "@gate:" + owner + "$", "the gate fault is armed");
            if (!sc.True(World.Bag.TryGetValue("gate", out var g), "row " + row + " built its gate"))
                return;
            var gate = (FaultGate)g!;
            sc.Equal(row, gate.Module, "a gate built in that module call belongs to row " + row);
            bool threw = false;
            try { gate.Ok(); } catch (InvalidOperationException) { threw = true; }
            sc.True(threw, "TC_QA_FAULT=" + Part(row) + "@gate:" + owner + " fires on that gate");
            sc.None(sc.Modules(), " was built (outside every module call|during )", "no QA note: the gate is attributed to its module");
        }

        /// <summary>A gate with the armed owner first built during another module's call (a cross-part static holder) is
        /// not armed; one note per arming says so, naming the module whose call built it. The part's own gate of that owner,
        /// built in its own Initialize, fires.</summary>
        private static void QaGateCrossModule(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_QA_FAULT"] = Part(28) + "@gate:hudgate";
            World.PlanFor(7).AfterInit = e => World.Bag["other"] = new FaultGate("hudgate", FaultPolicies.Standard);
            World.PlanFor(28).AfterInit = e => World.Bag["own"] = new FaultGate("hudgate", FaultPolicies.Standard);
            sc.Install();
            int previous = FaultGate.EnterModule(9);
            try { World.Bag["third"] = new FaultGate("hudgate", FaultPolicies.Standard); }
            finally { FaultGate.ExitModule(previous); }
            var notes = sc.Modules().Where(l => l.Contains(" was built during ")).ToList();
            sc.Seq(new[] { "TC_QA_FAULT=" + Part(28) + "@gate:hudgate: gate hudgate was built during " + Part(7) + "'s call and is not armed" }, notes,
                "one note per arming, for the first gate of the armed owner built during another module's call");
            sc.None(sc.Modules(), " was built outside every module call ", "no unattributed-gate note");
            var other = (FaultGate)World.Bag["other"];
            var own = (FaultGate)World.Bag["own"];
            var third = (FaultGate)World.Bag["third"];
            sc.True(other.Module == 7 && own.Module == 28 && third.Module == 9, "attribution: rows 7, 28 and 9 (" + other.Module + "," + own.Module + "," + third.Module + ")");
            bool Throws(FaultGate x) { try { x.Ok(); return false; } catch (InvalidOperationException) { return true; } }
            sc.True(Throws(own), "the armed part's own gate fires");
            sc.True(!Throws(other) && !Throws(third), "the gates built in other modules' calls do not");
        }

        /// <summary>After an all-off Install nothing runs later either: no counter line and no QA file from Frame (after the
        /// 30 s cadence) or at process exit, even with COOP_PROBE=1 (the pack did nothing, PackHost.cs:62).</summary>
        private static void AllOffProbeFiles(Sc sc)
        {
            sc.Env["COOP_PROBE"] = "1";
            sc.Env["TC_MODULES_DISABLE"] = "1";
            sc.Install();
            sc.Advance(31);
            ModuleHost.Frame(0.016);
            ModuleHost.AtExit();
            sc.Equal(0, sc.FileWrites, "no QA file after an all-off Install (files: " + string.Join(",", sc.Files.Keys) + ")");
            sc.Equal(0, sc.Hub().Count, "no HookHub line");
            var m = sc.Modules();
            sc.Equal(2, m.Count, "the start and the all-off line only: " + string.Join(" | ", m));
        }

        /// <summary>The Alpha2 self-rollback shape harmony.Unpatch(target, All, own id) (DeadCameraPatch.cs:73, OptHost.cs:197)
        /// on a target another module also patches: only the caller's own records are undone (no takeover); the other
        /// module's patch stays held and its own rollback removes it.</summary>
        private static void UnpatchOwnOwnerSharedTarget(Sc sc)
        {
            World.PlanFor(8).AfterInit = e => HookHub.Patch(e.Ctx.Id, e.Harmony, Targets.Named("X3"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PA)));
            World.PlanFor(10).AfterInit = e =>
            {
                HookHub.Patch(e.Ctx.Id, e.Harmony, Targets.Named("X3"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PB)));
                HookHub.Unpatch(e.Ctx.Id, e.Harmony, Targets.Named("X3"), HarmonyPatchType.All, e.Harmony.Id);
                throw new InvalidOperationException("stub row 10 failed after its own Unpatch");
            };
            sc.Install();
            sc.None(sc.Hub(), " takeover\\)$", "no takeover: the Unpatch named the caller's own owner");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [8] = Installed(8, 2), [10] = Failed(10, "stub row 10 failed after its own Unpatch", "rollback complete \\(2/2 steps\\)") }));
            sc.True(Patched(Targets.Named("X3"), World.OwnerOf(8)) && !Patched(Targets.Named("X3"), World.OwnerOf(10)), "row 8's patch stays, row 10's is gone");
            var states = HookHub.InstallLines().Skip(1).Select(l => l.Split('\t')).Where(c => c[4] == HookHub.TargetKey(Targets.Named("X3"))).Select(c => c[0] + ":" + c[7]).ToList();
            sc.Seq(new[] { "08:installed", "10:undone" }, states, "the X3 records: row 8 installed, row 10 undone by its own Unpatch");
            var rb = HookHub.Rollback(ModuleId.Inventory);
            sc.True(rb.Complete && rb.Steps == 2 && rb.Done == 2, "row 8's rollback: " + rb.Text + " " + string.Join(";", rb.Order));
            sc.True(!Patched(Targets.Named("X3")), "row 8's rollback removes its X3 patch");
        }

        /// <summary>Patch, Unpatch by owner, the same Patch again through HookHub, then a failure: the re-added patch is
        /// journaled again (a new installed record; the undone one does not hold it) and rolled back with the module.</summary>
        private static void UnpatchThenRepatch(Sc sc)
        {
            var p = World.PlanFor(19);
            p.NoDefaultPatch = true;
            p.AfterInit = e =>
            {
                HookHub.Patch(ModuleId.SyncFixes, e.Harmony, Targets.Named("X1"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
                HookHub.Unpatch(ModuleId.SyncFixes, e.Harmony, Targets.Named("X1"), HarmonyPatchType.All, e.Harmony.Id);
                HookHub.Patch(ModuleId.SyncFixes, e.Harmony, Targets.Named("X1"), prefix: HookHub.Prefix(typeof(Patches), nameof(Patches.PX)));
                World.Bag["patched"] = Patched(Targets.Named("X1"), e.Harmony.Id);
                throw new InvalidOperationException("stub CSF failed after a re-patch");
            };
            sc.Install();
            sc.True((bool)World.Bag["patched"], "the re-patch is on its target before the failure");
            ExpectTerminals(sc, Defaults(new Dictionary<int, string> { [19] = Failed(19, "stub CSF failed after a re-patch", "rollback complete \\(2/2 steps\\)") }));
            sc.True(!Patched(Targets.Named("X1")), "the re-added patch is rolled back");
            var states = HookHub.InstallLines().Skip(1).Select(l => l.Split('\t')).Where(c => c[0] == "19").Select(c => c[7]).ToList();
            sc.Seq(new[] { "undone", "rolledBack" }, states, "row 19's records: the first undone by its Unpatch, the re-patch rolled back");
        }

        /// <summary>Install(ModBase)'s post-install wiring (ModuleHost.WireAfterInstall): after a run with modules one
        /// GameInitReceiver (priority -1) is registered and the exit write hooked once per process; after a second Install
        /// (InstallOnce returned false) and after an all-off run nothing is registered.</summary>
        private static void WireAfterInstall(Sc sc)
        {
            sc.Install();
            var got = new List<GameInitReceiver>();
            int hooks = 0;
            sc.True(ModuleHost.WireAfterInstall(true, got.Add, () => hooks++), "a run with modules registers the game-init receiver");
            sc.Equal(1, got.Count, "one GameInitReceiver registered");
            sc.Equal(GameInitReceiver.GameInitPriority, got.Count == 1 ? ((global::ModCore.Events.IEventReceiver)got[0]).Priority : 0, "its priority");
            sc.Equal(1, hooks, "the exit write is hooked by the first wiring of the process (no other caller in the G10 child)");
            sc.True(!ModuleHost.WireAfterInstall(false, got.Add, () => hooks++) && got.Count == 1 && hooks == 1, "a call that did not install (InstallOnce false) registers nothing");
            sc.True(ModuleHost.WireAfterInstall(true, got.Add, () => hooks++) && got.Count == 2 && hooks == 1, "the exit write is hooked once per process");
            Cleanup();
            sc.Env["TC_MODULES_DISABLE"] = "1";
            sc.Install();
            got.Clear();
            sc.True(!ModuleHost.WireAfterInstall(true, got.Add, () => hooks++) && got.Count == 0 && hooks == 1, "an all-off run registers no receiver");
        }

        /// <summary>A stand-in DCCM receiver of IOnGameInit with a given priority that records when it ran.</summary>
        private sealed class OrderReceiver : global::ModCore.Events.IEventReceiver, global::ModCore.Events.Interfaces.Game.IOnGameInit
        {
            public const string Failure = "stand-in LocalSaveIsolation check failed";
            private readonly string _name;
            private readonly int _priority;
            private readonly bool _throws;
            private readonly List<string> _order;
            private readonly Sc _sc;

            public OrderReceiver(string name, int priority, bool throws, List<string> order, Sc sc)
            {
                _name = name;
                _priority = priority;
                _throws = throws;
                _order = order;
                _sc = sc;
            }

            int global::ModCore.Events.IEventReceiver.Priority => _priority;

            public void OnGameInit()
            {
                _order.Add(_name + ":" + _sc.Modules().Count(l => l.StartsWith("game init: ", StringComparison.Ordinal)));
                if (_throws)
                    throw new InvalidOperationException(Failure);
            }
        }
    }

    /// <summary>A minimal IL reader (the entry-call scenario).</summary>
    public static class Il
    {
        public sealed class Ins
        {
            public OpCode OpCode;
            public MethodBase? Method;
            public FieldInfo? Field;
        }

        private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (OpCode)f.GetValue(null)!).GroupBy(o => o.Value).ToDictionary(g => g.Key, g => g.First());

        public static List<Ins> Read(MethodBase m)
        {
            var bytes = m.GetMethodBody()!.GetILAsByteArray()!;
            var list = new List<Ins>();
            int i = 0;
            var typeArgs = m.DeclaringType!.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
            var methodArgs = m.IsGenericMethod ? m.GetGenericArguments() : null;
            while (i < bytes.Length)
            {
                short v = bytes[i++];
                if (v == 0xFE)
                    v = (short)(0xFE00 | bytes[i++]);
                var op = Codes[v];
                var ins = new Ins { OpCode = op };
                int size = op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(bytes, i),
                    _ => 4,
                };
                try
                {
                    if (op.OperandType == OperandType.InlineMethod)
                        ins.Method = m.Module.ResolveMethod(BitConverter.ToInt32(bytes, i), typeArgs, methodArgs);
                    else if (op.OperandType == OperandType.InlineField)
                        ins.Field = m.Module.ResolveField(BitConverter.ToInt32(bytes, i), typeArgs, methodArgs);
                }
                catch (Exception)
                {
                    // a member of an assembly this process cannot load: not a ModuleHost call (TwinCells.dll is loaded)
                }
                i += size;
                list.Add(ins);
            }

            return list;
        }
    }

    /// <summary>M1 B11a: a method named like CoopSyncFixes' level-identity prefix, in another type (opt-csf-present's R13
    /// negative: OptClient.PatchName must not accept it by its name).</summary>
    public static class OptStandIn
    {
        public static bool MatchTrackedNativeLevel(object level, ref bool __result) => true;
    }
}
