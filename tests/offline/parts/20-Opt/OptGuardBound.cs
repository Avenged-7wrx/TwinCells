// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9 bound suite bound.OptGuard (M1 B11-pre; migration design 4.1 row B11 "the OptGuardChecks bound suite on TwinCells.dll
// (closures <= 4096)"; suites.json later row Diag.optguard, Alpha2 CoopDiag/Test-OptGuardDisjoint.ps1 and Test-PackSuite.ps1
// suite 8; port review risks 1 and 15). Alpha2's OptGuardChecks rebuilt a superset of CoopOpt's guard closures from the
// base mod DLL by its own IL walk and checked that none of CoopDiag's 23 patch targets is in it (else CoopOpt switches its fast
// paths off: "patched by another module"). In TwinCells the closures are part 20's own: this suite installs row 20 through
// ModuleHost.InstallForTest on TwinCells.dll (OptClient and OptMinimap switched off by their inner switches, so nothing is
// patched and the mode runs collectible), lets OptHost bind (its guard walk reads IL through IlBytes from the file-loaded
// TwinCells.dll and GameProxy.dll: gap G2-B11-4) and reads the guards OptHost built.
//   guard   mode (M1 B11a: with CoopSyncFixes present): row 19 is a stand-in that installs nothing, so ModuleHost.Present(SyncFixes)
//           holds when row 20 installs after it, as in the game; the module lines (CoopOpt installed, harmony=0: OptHost binds only,
//           its patches are the end-init late installs, which G10 install-once and opt-csf-present check); the typed R11 lookup finds
//           CoopSyncFixes, so T1 binds (it no longer fails closed) and OptHost's three owner members are the CoopSyncFixes methods
//           MatchTrackedNativeLevel, Field and SaltBranchIdentity (R12); every guard (A1Guard, A3Guard, T1Guard, T2Chain, T3Proxy)
//           non-empty and at most 4096 methods (OptHostRules.MaxGuarded; risk 15: one assembly makes the closures follow all
//           TwinCells code a legacy root reaches); the union larger than 50 methods (Alpha2's closure-built check); CoopDiag's
//           patch targets (the 03-Diag rows of TwinCells.dll's own build data, TwinCells.PatchMethods.tsv) are not in the union
//           (Alpha2's not-guarded checks); and, for risk 1, the patch targets of every other built part (CoopSyncFixes' among them
//           since B11a) are listed against the union: each overlap is one check named "overlap <part> <target>" (the fast path whose
//           guard holds it sees a foreign patch and declines at run time, as Alpha2 did with the same parts in one pack), so a
//           batch that adds a patch inside a guard changes this suite's pinned count. M1 B11b: the five guard sizes and the union
//           are pinned in one check, guard-sizes-pinned (A1Guard 55, A3Guard 67, T1Guard 4, T2Chain 28, T3Proxy 30, union 109;
//           B11a-7's measurement): a dropped guarded assembly (mutant m20-guarded-no-modcore) passed every other check. M1 B11 fixes
//           round 1: OptClient's guarded set too (ClientGuard below: OptClient.Bind by reflection, nothing patched; its sizes by kind
//           pinned, risk 9's two settings members in it, CoopDiag's 23 targets not in it, each other part's target in it a named
//           "client-overlap" check); Alpha2's Test-OptGuardDisjoint.ps1 followed OptClient's roots as well.
//   csf-absent mode (M1 B11a): row 20 alone, so CoopSyncFixes is not Present: T1 fails closed with SRC's text "not installed:
//           CoopSyncFixes is not loaded" (OptHost.cs:297) and no owner member is bound; the other four items bind.
//   fm-harmony, fm-hashlink, fm-common  the converted DCCM file checks of part 20 (D-M1-08; checklist K4/K7; gap G9-P-8) under the
//           FileMatches seam (TestOverrides.FileMatches false for one file; nothing is patched in these modes, so they run
//           collectible): each sub-part asks for its files in SRC's order and fails closed with SRC's text, before any patch:
//           0Harmony.dll -> OptHost (BindShared, its fourth check), OptClient (Bind, its first) and OptMinimap (Bind, its third)
//           are not installed; HashlinkSharp.dll -> all three (OptHost and OptMinimap first, OptClient third); ModCore.Common.dll
//           -> OptHost only (OptClient and OptMinimap ask for no such file; they are switched off in that mode, else they would patch).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using TwinCells.Platform;

namespace TwinCells.Tests.Parts.Bound
{
    public static class OptGuardBound
    {
        private const BindingFlags SF = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

        private static List<string[]> PatchMethodRows()
        {
            using var s = typeof(ModuleHost).Assembly.GetManifestResourceStream("TwinCells.PatchMethods.tsv") ?? throw new InvalidOperationException("TwinCells.dll lacks TwinCells.PatchMethods.tsv");
            using var r = new StreamReader(s, System.Text.Encoding.UTF8);
            var rows = new List<string[]>();
            string? l;
            while ((l = r.ReadLine()) != null)
            {
                if (l.Length == 0 || l.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var c = l.Split('\t');
                if (c.Length >= 6 && c[5].Contains("::", StringComparison.Ordinal))
                    rows.Add(c);
            }

            return rows;
        }

        // M1 B11a: row 19 as a stand-in that installs nothing (Installed, so ModuleHost.Present(SyncFixes) when row 20 installs
        // after it, as the real part 19 is in the game; offline the real row 19 fails at its first native subscription), beside the
        // real row 20; otherwise the code table and TwinCells.dll's build data, as BoundKit.Install.
        private static void InstallWithCsfStandIn(BoundRun run)
        {
            BoundKit.BuildData(out var rows, out var layout);
            var table = ModuleTable.Rows.Select(r => r.Id == ModuleId.SyncFixes ? r.WithCreate(ctx => new ModuleInstance(new object(), () => { }, frame: dt => { })) : r).ToList();
            var o = new TestOverrides { Environment = _ => null, Transpilers = rows, Layout = layout, Dll = "g9", Build = "g9" };
            ModuleHost.InstallForTest(table, new[] { ModuleId.SyncFixes, ModuleId.Opt }, run.Sink, o);
        }

        private static bool Same(object? a, MemberInfo b) => a is MemberInfo m && m.MetadataToken == b.MetadataToken && m.Module == b.Module;

        public static List<string> Run(Assembly suite, IReadOnlyDictionary<string, string> settings)
        {
            var run = new BoundRun();
            string mode = settings["Mode"];
            if (mode.StartsWith("fm-", StringComparison.Ordinal))
                return FileModes(run, mode);
            if (mode != "guard" && mode != "csf-absent")
                throw new ArgumentException("unknown mode " + mode);
            bool csf = mode == "guard";
            var saved = new Dictionary<string, string?>();
            foreach (var n in new[] { "COOP_OPT_CLIENT_DISABLE", "COOP_OPT_MINIMAP_DISABLE" })
                saved[n] = Environment.GetEnvironmentVariable(n);
            try
            {
                // OptCore.Off reads the process environment (SRC OptCore.cs:35), so this driver sets the two inner switches
                Environment.SetEnvironmentVariable("COOP_OPT_CLIENT_DISABLE", "1");
                Environment.SetEnvironmentVariable("COOP_OPT_MINIMAP_DISABLE", "1");
                if (csf)
                    InstallWithCsfStandIn(run);
                else
                    BoundKit.Install(run, new Dictionary<string, string>(), ModuleId.Opt);
                var host = typeof(global::OptHost);
                object Item(string id) => host.GetField(id, SF)!.GetValue(null)!;
                bool Installed(object it) => (bool)it.GetType().GetField("Installed")!.GetValue(it)!;
                string Reason(object it) => (string)it.GetType().GetField("Reason")!.GetValue(it)!;
                object? H(string name) => host.GetField(name, SF)!.GetValue(null);
                var t1 = Item("T1");
                if (!csf)
                {
                    run.One("csf-absent-module-line", "^CoopOpt 0\\.1\\.0-candidate installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                    run.Check("csf-absent-host-bound", (bool)H("_bound")!, "OptHost did not bind");
                    run.Check("csf-absent-not-present", !ModuleHost.Present(ModuleId.SyncFixes), "CoopSyncFixes is Present");
                    run.Check("csf-absent-t1-fails-closed", !Installed(t1) && Reason(t1) == "not installed: CoopSyncFixes is not loaded", "T1 " + Reason(t1));
                    run.Check("csf-absent-no-owner", H("OwnerPrefix") == null && H("OwnerField") == null && H("OwnerSalt") == null && (string?)H("OwnerError") == "CoopSyncFixes is not loaded",
                              "owner error " + H("OwnerError"));
                    foreach (var id in new[] { "A1", "A3", "T2", "T3" })
                        run.Check("csf-absent-" + id + "-bound", Installed(Item(id)), id + " " + Reason(Item(id)));
                    run.Check("csf-absent-nothing-patched", HookHub.InstallLines().All(l => !l.StartsWith("20\t", StringComparison.Ordinal)), "part 20 journaled a patch");
                    return run.Lines;
                }

                run.One("guard-csf-stand-in-line", "^CoopSyncFixes \\S+ installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                run.Check("guard-csf-present", ModuleHost.Present(ModuleId.SyncFixes), "CoopSyncFixes is not Present");
                run.One("guard-module-line", "^CoopOpt 0\\.1\\.0-candidate installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                run.Check("guard-host-bound", (bool)H("_bound")!, "OptHost did not bind");
                var methods = typeof(global::CoopSyncFixes).GetMethods(SF);
                var prefix = methods.Single(m => m.Name == "MatchTrackedNativeLevel");
                var field = methods.Single(m => m.Name == "Field" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
                var salt = methods.Single(m => m.Name == "SaltBranchIdentity");
                run.Check("guard-owner-typed", Same(H("OwnerPrefix"), prefix) && Same(H("OwnerField"), field) && Same(H("OwnerSalt"), salt) && H("OwnerError") == null,
                          "owner members " + (H("OwnerPrefix") as MemberInfo)?.Name + ", " + (H("OwnerField") as MemberInfo)?.Name + ", " + (H("OwnerSalt") as MemberInfo)?.Name + "; error " + H("OwnerError"));
                foreach (var id in new[] { "A1", "A3", "T1", "T2", "T3" })
                    run.Check("guard-" + id + "-bound", Installed(Item(id)) && Reason(Item(id)) == "bound, patched at game end-init", id + " " + Reason(Item(id)));
                var union = new HashSet<string>(StringComparer.Ordinal);
                var byGuard = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                var sizes = new List<string>();
                foreach (var g in new[] { "A1Guard", "A3Guard", "T1Guard", "T2Chain", "T3Proxy" })
                {
                    var guard = host.GetField(g, SF)!.GetValue(null);
                    var guarded = guard == null ? Array.Empty<MethodBase>() : (MethodBase[])guard.GetType().GetField("Methods")!.GetValue(guard)!;
                    var keys = new HashSet<string>(guarded.Select(m => HookHub.TargetKey(m)), StringComparer.Ordinal);
                    byGuard[g] = keys;
                    union.UnionWith(keys);
                    sizes.Add(g + "=" + guarded.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    run.Check("guard-" + g + "-size-" + guarded.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), guarded.Length > 0 && guarded.Length <= 4096,
                              g + " has " + guarded.Length + " methods (OptHostRules.MaxGuarded 4096)");
                }

                // M1 B11b (mutant m20-guarded-no-modcore of offline verification: OptHost.Guarded without the ModCore assembly passed every
                // mode, since each size check above only bounds its guard): the five guard sizes and the union are pinned (B11a-7's
                // measurement); a change of the guarded set, or of the legacy or framework code a walk follows, fails here and is
                // re-pinned after review
                sizes.Add("union=" + union.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                // IsSyncMob now reads the host option on the current transport as well as the local menu. NET13 B56: T3's cinematic
                // handler asks HostStrikes.ReplayingShared first.
                const string pinnedSizes = "A1Guard=57,A3Guard=69,T1Guard=4,T2Chain=28,T3Proxy=31,union=112";
                run.Check("guard-sizes-pinned", string.Join(",", sizes) == pinnedSizes,
                          "guard sizes " + string.Join(",", sizes) + ", pinned " + pinnedSizes);

                run.Check("guard-T1Guard-holds-csf", byGuard["T1Guard"].Contains(HookHub.TargetKey(prefix)) && byGuard["T1Guard"].Contains(HookHub.TargetKey(field)),
                          "T1Guard lacks CoopSyncFixes' MatchTrackedNativeLevel or Field (SRC OptHostTargets.cs:61)");
                run.Check("guard-closure-built-" + union.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), union.Count > 50, "union " + union.Count);
                var rows = PatchMethodRows();
                var diag = rows.Where(c => c[2] == "03-Diag").Select(c => c[5]).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
                run.Check("guard-diag-targets-" + diag.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), diag.Count == 23, "CoopDiag has " + diag.Count + " targets in the build data, expected 23");
                foreach (var t in diag)
                    run.Check("not-guarded 03-Diag " + t, !union.Contains(t), "in " + string.Join(",", byGuard.Where(kv => kv.Value.Contains(t)).Select(kv => kv.Key)));
                foreach (var c in rows.Where(c => c[2] != "03-Diag" && c[2] != "20-Opt").Select(c => (Part: c[2], Target: c[5])).Distinct().OrderBy(x => x.Part, StringComparer.Ordinal).ThenBy(x => x.Target, StringComparer.Ordinal))
                    if (union.Contains(c.Target))
                        run.Check("overlap " + c.Part + " " + c.Target + " in " + string.Join("+", byGuard.Where(kv => kv.Value.Contains(c.Target)).Select(kv => kv.Key)), true);
                ClientGuard(run, rows, diag);
                run.Check("guard-nothing-patched", HookHub.InstallLines().All(l => !l.StartsWith("20\t", StringComparison.Ordinal) && !l.StartsWith("19\t", StringComparison.Ordinal)), "part 19 or 20 journaled a patch");
            }
            finally
            {
                foreach (var kv in saved)
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }

        // M1 B11 fixes round 1 (verifier finding "bound.OptGuard checks only OptHost's five guards; OptClient's guarded set, which
        // Alpha2's OptGuardChecks superset covered, is never checked against other parts' targets"; plant b6): mode guard also binds
        // OptClient (its Bind, reflection only: no patch, no game state; OptClient stays switched off, so its Install never runs) and
        // reads the set its guard checks (_guarded, SRC OptClient.cs:266-284): its size by kind pinned (Hook 1, LevelMatch 1, Mirrored 35;
        // the verifier's probe counted 37), the two settings members of risk 9 in it, CoopDiag's 23 patch targets not in it (Alpha2's
        // Test-OptGuardDisjoint.ps1 followed OptClient's roots too), and every other built part's patch target in it one named check
        // "client-overlap <part> <target> as <kind>" (today CoopSyncFixes' MatchTrackedNativeLevel prefix on its LevelMatch target, the one
        // foreign patch OptClient accepts), so a batch that adds a patch inside the set changes the pinned count.
        private static void ClientGuard(BoundRun run, List<string[]> rows, List<string> diag)
        {
            var client = typeof(global::OptClient);
            string? error = null;
            try { client.GetMethod("Bind", SF)!.Invoke(null, null); }
            catch (TargetInvocationException e) { error = e.InnerException?.GetType().Name + ": " + e.InnerException?.Message; }
            var set = client.GetField("_guarded", SF)!.GetValue(null) as Array;
            run.Check("client-bound", error == null && set != null, "OptClient.Bind: " + (error ?? "no guarded set"));
            if (set == null)
                return;
            var guarded = new List<(string Key, string Kind)>();
            foreach (var e in set)
            {
                var t = e!.GetType();
                var m = (MethodBase)t.GetField("Item1")!.GetValue(e)!;
                guarded.Add((HookHub.TargetKey(m), t.GetField("Item2")!.GetValue(e)!.ToString()!));
            }

            string sizes = string.Join(",", guarded.GroupBy(g => g.Kind).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + "=" + g.Count().ToString(System.Globalization.CultureInfo.InvariantCulture)))
                           + ",total=" + guarded.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            run.Check("client-guard-sizes-pinned", sizes == "Hook=1,LevelMatch=1,Mirrored=35,total=37", "OptClient's guarded set " + sizes + ", pinned Hook=1,LevelMatch=1,Mirrored=35,total=37");
            var keys = new HashSet<string>(guarded.Select(g => g.Key), StringComparer.Ordinal);
            run.Check("client-guard-distinct", keys.Count == guarded.Count, "OptClient's guarded set names " + keys.Count + " distinct methods in " + guarded.Count + " rows");
            var settings = typeof(global::DeadCellsMultiplayerMod.MultiplayerSettingsStorage);
            var risk9 = new[] { "EnsureLegacyImportUnsafe", "WriteLegacyImportMarker" }.Select(n => HookHub.TargetKey(settings.GetMethods(SF).Single(x => x.Name == n))).ToList();
            run.Check("client-guard-risk9", risk9.All(k => guarded.Contains((k, "Mirrored"))), "OptClient mirrors MultiplayerSettingsStorage.EnsureLegacyImportUnsafe and WriteLegacyImportMarker (M0b's EnsureDataNormalizedUnsafe calls them; port review risk 9)");
            foreach (var t in diag)
                run.Check("client-not-guarded 03-Diag " + t, !keys.Contains(t), "in OptClient's guarded set");
            foreach (var c in rows.Where(c => c[2] != "03-Diag" && c[2] != "20-Opt").Select(c => (Part: c[2], Target: c[5])).Distinct().OrderBy(x => x.Part, StringComparer.Ordinal).ThenBy(x => x.Target, StringComparer.Ordinal))
                if (keys.Contains(c.Target))
                    run.Check("client-overlap " + c.Part + " " + c.Target + " as " + string.Join("+", guarded.Where(g => g.Key == c.Target).Select(g => g.Kind)), true);
        }

        private static List<string> FileModes(BoundRun run, string mode)
        {
            string file = mode switch { "fm-harmony" => "0Harmony.dll", "fm-hashlink" => "HashlinkSharp.dll", "fm-common" => "ModCore.Common.dll", _ => throw new ArgumentException("unknown mode " + mode) };
            bool subPartsOff = mode == "fm-common";
            var saved = new Dictionary<string, string?>();
            foreach (var n in new[] { "COOP_OPT_CLIENT_DISABLE", "COOP_OPT_MINIMAP_DISABLE" })
                saved[n] = Environment.GetEnvironmentVariable(n);
            var asked = new List<string>();
            try
            {
                Environment.SetEnvironmentVariable("COOP_OPT_CLIENT_DISABLE", subPartsOff ? "1" : null);
                Environment.SetEnvironmentVariable("COOP_OPT_MINIMAP_DISABLE", subPartsOff ? "1" : null);
                BoundKit.BuildData(out var rows, out var layout);
                var o = new TestOverrides { Environment = _ => null, Transpilers = rows, Layout = layout, Dll = "g9", Build = "g9", FileMatches = n => { asked.Add(n); return n != file; } };
                ModuleHost.InstallForTest(ModuleTable.Rows, new[] { ModuleId.Opt }, run.Sink, o);
                run.One(mode + "-module-line", "^CoopOpt 0\\.1\\.0-candidate installed in \\d+ ms: harmony=0 transpilers=0 hooks=0 adopted=0$");
                var host = typeof(global::OptHost);
                run.Check(mode + "-host-not-bound", !(bool)host.GetField("_bound", SF)!.GetValue(null)!, "OptHost bound although " + file + " does not match");
                string want = mode switch
                {
                    "fm-harmony" => "HashlinkSharp.dll,ModCore.Common.dll,0Harmony.dll,0Harmony.dll,HashlinkSharp.dll,0Harmony.dll",
                    "fm-hashlink" => "HashlinkSharp.dll,0Harmony.dll,HashlinkSharp.dll,HashlinkSharp.dll",
                    _ => "HashlinkSharp.dll,ModCore.Common.dll",
                };
                run.Check(mode + "-files-asked", string.Join(",", asked) == want, "asked [" + string.Join(",", asked) + "], expected [" + want + "]");
                if (!subPartsOff)
                {
                    run.Check(mode + "-client-not-installed", !global::OptClient.FastPathOn && !(bool)typeof(global::OptClient).GetField("_installed", SF)!.GetValue(null)!, "OptClient installed");
                    run.Check(mode + "-minimap-not-installed", !(bool)typeof(global::OptMinimap).GetField("_installed", SF)!.GetValue(null)!, "OptMinimap installed");
                }
                run.Check(mode + "-nothing-patched", HookHub.InstallLines().All(l => !l.StartsWith("20\t", StringComparison.Ordinal)), "part 20 journaled a patch");
            }
            finally
            {
                foreach (var kv in saved)
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                ModuleHost.ResetForTest();
            }

            return run.Lines;
        }
    }
}
