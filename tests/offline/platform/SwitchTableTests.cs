// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Offline tests of src/Platform/SwitchTable.cs (M1 B2a; migration design 1.6, D-M1-09, D-M1-10, D-M1-18): the table against
// the design (canonical names, aliases incl. the COOP_PACK_* names and the promoted part switches, part names), gate G11's
// rules on Describe(), the "1 only" value rule, precedence between canonical and aliases, alias resolution for every row,
// the global switch, the QA switches (only with COOP_PROBE=1, canonical before alias, value syntax), the retired names and
// the notes. The environment is a dictionary: no process variable is read or written.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TwinCells.Platform;

namespace TwinCells.Tests.Offline
{
    public static class SwitchTableTests
    {
        // migration design table 1.2 (ModuleId, Alpha2 part) and 1.6 (canonical name), parts.json order; the COOP_PACK_* row
        // switches of the pack (SRC pack/PartTable.g.cs:7-36).
        private static readonly string[][] Design =
        {
            new[] { "CorpseRotation", "CoopCorpseRotationFix", "TC_CORPSE_ROTATION_DISABLE", "COOP_PACK_CORPSE_ROTATION_DISABLE" },
            new[] { "DeadCamera", "CoopDeadCameraFix", "TC_DEAD_CAMERA_DISABLE", "COOP_PACK_DEAD_CAMERA_DISABLE" },
            new[] { "Diag", "CoopDiag", "TC_DIAG_DISABLE", "COOP_PACK_DIAG_DISABLE" },
            new[] { "DialogPresence", "CoopDialogPresenceFix", "TC_DIALOG_PRESENCE_DISABLE", "COOP_PACK_DIALOG_PRESENCE_DISABLE" },
            new[] { "DownedAnchor", "CoopDownedAnchorFix", "TC_DOWNED_ANCHOR_DISABLE", "COOP_PACK_DOWNED_ANCHOR_DISABLE" },
            new[] { "Flint", "CoopFlintFix", "TC_FLINT_DISABLE", "COOP_PACK_FLINT_DISABLE" },
            new[] { "Frame", "CoopFrameFix", "TC_FRAME_DISABLE", "COOP_PACK_FRAME_DISABLE" },
            new[] { "Inventory", "CoopInventoryFix", "TC_INVENTORY_DISABLE", "COOP_PACK_INVENTORY_DISABLE" },
            new[] { "Load", "CoopLoadFix", "TC_LOAD_DISABLE", "COOP_PACK_LOAD_DISABLE" },
            new[] { "Lobby", "CoopLobby", "TC_LOBBY_DISABLE", "COOP_PACK_LOBBY_DISABLE" },
            new[] { "MobRegistration", "CoopMobRegistrationFix", "TC_MOB_REGISTRATION_DISABLE", "COOP_PACK_MOB_REGISTRATION_DISABLE" },
            new[] { "Network", "CoopNetworkFixes", "TC_NETWORK_DISABLE", "COOP_PACK_NETWORK_DISABLE" },
            new[] { "Perf", "CoopPerfFix", "TC_PERF_DISABLE", "COOP_PACK_PERF_DISABLE" },
            new[] { "Revive", "CoopReviveFix", "TC_REVIVE_BOUNDARY_DISABLE", "COOP_PACK_REVIVE_DISABLE" },
            new[] { "RuneDrop", "CoopRuneDropFix", "TC_RUNE_DROP_DISABLE", "COOP_PACK_RUNE_DROP_DISABLE" },
            new[] { "ShrineDeath", "CoopShrineDeathFix", "TC_SHRINE_DEATH_DISABLE", "COOP_PACK_SHRINE_DEATH_DISABLE" },
            new[] { "Shrine", "CoopShrineFix", "TC_SHRINE_DISABLE", "COOP_PACK_SHRINE_DISABLE" },
            new[] { "SteamInvite", "CoopSteamInviteFix", "TC_STEAM_INVITE_DISABLE", "COOP_PACK_STEAM_INVITE_DISABLE" },
            new[] { "SyncFixes", "CoopSyncFixes", "TC_SYNC_FIXES_DISABLE", "COOP_PACK_SYNC_FIXES_DISABLE" },
            new[] { "Opt", "CoopOpt", "TC_OPT_DISABLE", "COOP_PACK_OPT_DISABLE" },
            new[] { "BossOutro", "CoopBossOutroFix", "TC_BOSSOUTRO_DISABLE", "COOP_PACK_BOSSOUTRO_DISABLE" },
            new[] { "BossTarget", "CoopBossTargetFix", "TC_BOSS_TARGET_DISABLE", "COOP_PACK_BOSS_TARGET_DISABLE" },
            new[] { "BranchVisibility", "CoopBranchVisibilityFix", "TC_BRANCH_VISIBILITY_DISABLE", "COOP_PACK_BRANCH_VISIBILITY_DISABLE" },
            new[] { "Combo", "CoopComboFix", "TC_COMBO_DISABLE", "COOP_PACK_COMBO_DISABLE" },
            new[] { "DeathSound", "CoopDeathSoundFix", "TC_DEATH_SOUND_DISABLE", "COOP_PACK_DEATH_SOUND_DISABLE" },
            new[] { "Nameplate", "CoopNameplateFix", "TC_NAMEPLATE_DISABLE", "COOP_PACK_NAMEPLATE_DISABLE" },
            new[] { "Pad", "CoopPadFix", "TC_PAD_DISABLE", "COOP_PACK_PAD_DISABLE" },
            new[] { "PartyHud", "CoopPartyHud", "TC_PARTY_HUD_DISABLE", "COOP_PACK_PARTY_HUD_DISABLE" },
            new[] { "ReviveCost", "CoopReviveCostFix", "TC_REVIVE_COST_DISABLE", "COOP_PACK_REVIVE_COST_DISABLE" },
            new[] { "TransitionGate", "CoopTransitionGate", "TC_TRANSITION_GATE_DISABLE", "COOP_PACK_TRANSITION_GATE_DISABLE" },
        };

        private static SwitchSnapshot Read(params string[] pairs)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < pairs.Length; i += 2)
                env[pairs[i]] = pairs[i + 1];
            return SwitchTable.Read(n => env.TryGetValue(n, out var v) ? v : null);
        }

        private static int[] OffRows(SwitchSnapshot s) => Enumerable.Range(1, ModuleTable.Count).Where(s.IsOff).ToArray();

        public static void TestDifficultySwitches(TestContext ctx)
        {
            string off = SwitchTable.DifficultyOffName;
            TestContext.True(!Read().DifficultyOff, "default enables presets");
            TestContext.True(!Read(off, "true").DifficultyOff, "disable requires the value 1");
            TestContext.True(Read(off, "1").DifficultyOff, "difficulty kill switch");
            TestContext.True(Read(SwitchTable.AllCanonical, "1").DifficultyOff, "global module control uses legacy HP");
        }

        private static void NoteContains(SwitchSnapshot s, string fragment) =>
            TestContext.True(s.Notes.Any(n => n.Contains(fragment, StringComparison.Ordinal)), "expected a note containing '" + fragment + "', got: [" + string.Join(" | ", s.Notes) + "]");

        // ---------------------------------------------------------------- the table
        public static void TestRowsMatchDesign(TestContext ctx)
        {
            TestContext.Equal(31, SwitchTable.Rows.Count, "module rows");
            for (int i = 0; i < 30; i++)
            {
                var r = SwitchTable.Rows[i];
                var d = Design[i];
                TestContext.Equal(i + 1, r.Number, "row number");
                TestContext.Equal(d[0], r.ModuleId, "ModuleId of row " + (i + 1));
                TestContext.Equal(d[1], r.Part, "part name of row " + (i + 1));
                TestContext.Equal(d[2], r.Canonical, "canonical name of row " + (i + 1));
                TestContext.True(r.Aliases.Contains(d[3]), "row " + (i + 1) + " has the pack switch " + d[3] + " as an alias (D-M1-09)");
                TestContext.Equal(d[3], r.Aliases[r.Aliases.Count - 1], "the pack switch is the last alias of row " + (i + 1));
                TestContext.Equal(r, SwitchTable.RowOfPart(d[1]), "RowOfPart " + d[1]);
                TestContext.Equal(r, SwitchTable.RowOfFolder((i + 1).ToString("00") + "-" + d[0]), "RowOfFolder of row " + (i + 1));
            }

            // the three promoted inner names of parts 1, 2, 14 (D-M1-09, D-M1-18), each the first alias of its row
            TestContext.Equal("COOP_CORPSE_ROTATION_DISABLE", SwitchTable.Rows[0].Aliases[0], "row 1 promoted alias");
            TestContext.Equal("COOP_SYNC_DISABLE_DEAD_CAMERA", SwitchTable.Rows[1].Aliases[0], "row 2 promoted alias");
            TestContext.Equal("COOP_REVIVE_BOUNDARY_DISABLE", SwitchTable.Rows[13].Aliases[0], "row 14 promoted alias");
            foreach (var r in SwitchTable.Rows)
                TestContext.Equal(r.Number == 31 ? 0 : r.Number == 1 || r.Number == 2 || r.Number == 14 ? 2 : 1, r.Aliases.Count, "alias count of row " + r.Number);
            var guide = SwitchTable.RowOfFolder("31-CoopGuide");
            TestContext.True(guide != null && guide.Part == "CoopGuide" && guide.Canonical == "TC_GUIDE_DISABLE" &&
                             guide.Internal.Count == 0, "guide registers only its install kill switch");
            TestContext.True(SwitchTable.RowOfPart("coopsyncfixes") == null && SwitchTable.RowOfPart("CoopPack") == null && SwitchTable.RowOfPart(null) == null, "RowOfPart is exact");
            TestContext.True(SwitchTable.RowOfFolder("19-Opt") == null && SwitchTable.RowOfFolder("31-X") == null && SwitchTable.RowOfFolder("7-Frame") == null, "RowOfFolder is exact");
        }

        public static void TestDescribeObeysG11Rules(TestContext ctx)
        {
            var lines = SwitchTable.Describe();
            var line = new Regex("^(canonical|alias|inner|innerPrefix|qa|internal|retired)\t([1-9]|[12][0-9]|3[01]|all|-)\t[A-Z][A-Z0-9_]*$");
            foreach (var l in lines)
                TestContext.True(line.IsMatch(l), "G11 contract line: " + l.Replace("\t", "<TAB>"));
            var rows = lines.Select(l => l.Split('\t')).ToList();
            var named = rows.Where(c => c[0] != "innerPrefix").ToList();
            var dup = named.GroupBy(c => c[2].ToUpperInvariant()).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            TestContext.True(dup.Count == 0, "names unique ignoring case: " + string.Join(", ", dup));
            var prefixes = rows.Where(c => c[0] == "innerPrefix").Select(c => c[2]).ToList();
            foreach (var c in rows.Where(c => c[0] == "canonical"))
            {
                TestContext.True(c[2].StartsWith("TC_", StringComparison.Ordinal), "canonical starts with TC_: " + c[2]);
                TestContext.True(!prefixes.Any(p => c[2].StartsWith(p, StringComparison.OrdinalIgnoreCase)), "canonical " + c[2] + " starts with no inner prefix");
            }

            TestContext.True(!rows.Any(c => string.Equals(c[2], "TC_CORPSE_MODE", StringComparison.OrdinalIgnoreCase)), "no name is TC_CORPSE_MODE (M4)");
            TestContext.True(rows.Any(c => c[0] == "internal" && c[1] == "18" && c[2] == "COOP_STEAM_INVITE_NONCE"), "COOP_STEAM_INVITE_NONCE declared (row 18)");
            string Count(string kind) => kind + "=" + rows.Count(c => c[0] == kind);
            // M2 BETA1 B4: + canonical TC_SHARED_LOOT_DISABLE; TC_QA_SHARED_LOOT moved from qa to retired
            // M2 B11 GC: + inner COOP_FRAME_GCROOT_DISABLE (row 7)
            // NET13 B56: COOP_COMBO_PARTB_DISABLE moved from inner to retired
            TestContext.Equal("canonical=35 alias=34 inner=124 innerPrefix=4 qa=5 internal=2 retired=4",
                string.Join(" ", new[] { "canonical", "alias", "inner", "innerPrefix", "qa", "internal", "retired" }.Select(Count)), "Describe() counts");
            // every name a row reads but does not declare is declared by another row
            foreach (var r in SwitchTable.Rows)
                foreach (var name in r.Reads)
                    TestContext.True(SwitchTable.Rows.Any(o => o.Number != r.Number && o.Inner.Contains(name)), "row " + r.Number + " reads " + name + ", which another row declares");
            // the global, QA, counter and retired names of 1.6
            foreach (var want in new[] { "canonical\tall\tTC_MODULES_DISABLE", "alias\tall\tCOOP_PACK_DISABLE", "qa\t-\tTC_QA_MODULE_FAIL_AFTER", "qa\t-\tCOOP_QA_PACK_FAIL_AFTER",
                                         "qa\t-\tTC_QA_FAULT", "qa\t-\tTC_QA_STALL", "qa\t-\tCOOP_QA_RX_DROP", "canonical\t-\tTC_PATCH_COUNTERS_DISABLE", "internal\t-\tCOOP_PROBE",
                                         "canonical\t-\tTC_DIFFICULTY_DISABLE", "canonical\t-\tTC_SHARED_LOOT_DISABLE",
                                         "inner\t-\tTC_RX_ADAPTIVE_DRAIN", "inner\t-\tTC_RX_FENCE_LOOP", "inner\t-\tTC_RX_DECODE_OUTSIDE_LOCK",
                                         "inner\t-\tTC_REMOTE_WEAPON_FTIME", "inner\t-\tTC_HELD_HIT_MAX_MS",
                                         "inner\t-\tTC_PLAYOUT_VARIANT", "inner\t-\tTC_PRESENCE_FRAME_CLOCK",
                                         "inner\t-\tTC_MOB_PREDICTION_DISABLE", "inner\t-\tTC_MOB_HOST_CLOCK",
                                         "inner\t-\tTC_MOB_FLYER_ALPHA", "inner\t-\tTC_MOB_TOMBSTONE_DIET",
                                         "inner\t-\tTC_MOB_KILL_PENDING", "inner\t-\tTC_STEAM_POSE_LATEST_WINS",
                                         "inner\t-\tTC_SEND_COALESCE",
                                         "retired\t-\tCOOP_PACK_SHARED_PROXY_DISABLE", "retired\t-\tCOOP_QA_OPT_T3_SYMBOLIC", "retired\t-\tTC_QA_SHARED_LOOT", "retired\t-\tCOOP_COMBO_PARTB_DISABLE", "inner\t10\tCOOP_LOBBY_VERSION_DISABLE",
                                         "inner\t19\tCOOP_SYNC_DISABLE_COLORS", "inner\t19\tCOOP_SYNC_DISABLE_BRANCHES", "inner\t19\tCOOP_SYNC_DISABLE_ELEVATOR_REQUEST", "innerPrefix\t19\tCOOP_SYNC_DISABLE_" })
                TestContext.True(lines.Contains(want), "Describe() has " + want.Replace("\t", "<TAB>"));
            TestContext.Equal(44, SwitchTable.Rows[18].Inner.Count(n => n.StartsWith("COOP_SYNC_DISABLE_", StringComparison.Ordinal)), "CSF's 43 COOP_SYNC_DISABLE_* names (1.6 row 19) and NET13 B59's ELEVATOR_REQUEST");
        }

        // ---------------------------------------------------------------- values and precedence
        public static void TestNothingSetEverythingOn(TestContext ctx)
        {
            var s = Read();
            TestContext.Equal(0, OffRows(s).Length, "rows off");
            TestContext.True(!s.AllOff && s.AllOffLine == null && !s.Probe && !s.CountersDisabled && s.FailAfter == null && s.Fault == null && s.Stall == null, "nothing armed");
            TestContext.Equal(0, s.Notes.Count, "notes");
            var e = Read("TC_DEAD_CAMERA_DISABLE", "", "COOP_PACK_DISABLE", "");
            TestContext.True(OffRows(e).Length == 0 && !e.AllOff && e.Notes.Count == 0, "an empty value is unset");
        }

        public static void TestCanonicalSwitchOffOneRow(TestContext ctx)
        {
            var s = Read("TC_DEAD_CAMERA_DISABLE", "1");
            TestContext.Equal("2", string.Join(",", OffRows(s)), "rows off");
            var m = s.Module(2);
            TestContext.True(m.Off && m.By == "TC_DEAD_CAMERA_DISABLE" && !m.ByAlias, "off by the canonical name");
            TestContext.Equal("CoopDeadCameraFix switched off by TC_DEAD_CAMERA_DISABLE", s.OffLine(2), "off line");
            TestContext.Equal("[TwinCells.Modules] CoopDeadCameraFix switched off by TC_DEAD_CAMERA_DISABLE", SwitchTable.LogPrefix + s.OffLine(2), "the logged line");
            bool threw = false;
            try { s.OffLine(1); } catch (InvalidOperationException) { threw = true; }
            TestContext.True(threw, "OffLine of a row that is on throws");
        }

        public static void TestEveryAliasResolvesToItsRow(TestContext ctx)
        {
            foreach (var r in SwitchTable.Rows)
            {
                foreach (var alias in r.Aliases)
                {
                    var s = Read(alias, "1");
                    TestContext.Equal(r.Number.ToString(), string.Join(",", OffRows(s)), "rows off by " + alias);
                    TestContext.True(s.Module(r.Number).ByAlias, alias + " is an alias");
                    TestContext.Equal(r.Part + " switched off by " + alias + " (alias of " + r.Canonical + ")", s.OffLine(r.Number), "off line for " + alias);
                    TestContext.True(!s.AllOff, alias + " does not switch all modules off");
                }

                var c = Read(r.Canonical, "1");
                TestContext.Equal(r.Number.ToString(), string.Join(",", OffRows(c)), "rows off by " + r.Canonical);
                foreach (var inner in r.Inner)
                {
                    var i = Read(inner, "1");
                    TestContext.True(OffRows(i).Length == 0 && i.Notes.Count == (inner == "COOP_LOBBY_VERSION_DISABLE" ? 1 : 0), "inner name " + inner + " switches no module off at install");
                }
            }
        }

        public static void TestPrecedenceAndConflicts(TestContext ctx)
        {
            // canonical and alias both 1: the canonical name is named
            var a = Read("COOP_PACK_DEAD_CAMERA_DISABLE", "1", "TC_DEAD_CAMERA_DISABLE", "1", "COOP_SYNC_DISABLE_DEAD_CAMERA", "1");
            TestContext.Equal("TC_DEAD_CAMERA_DISABLE", a.Module(2).By, "canonical first");
            TestContext.Equal(0, a.Notes.Count, "agreeing values give no note");
            // two aliases: table order (the promoted name before COOP_PACK_*)
            var b = Read("COOP_PACK_CORPSE_ROTATION_DISABLE", "1", "COOP_CORPSE_ROTATION_DISABLE", "1");
            TestContext.Equal("COOP_CORPSE_ROTATION_DISABLE", b.Module(1).By, "first alias in table order");
            var b2 = Read("COOP_PACK_REVIVE_DISABLE", "1");
            TestContext.Equal("CoopReviveFix switched off by COOP_PACK_REVIVE_DISABLE (alias of TC_REVIVE_BOUNDARY_DISABLE)", b2.OffLine(14), "row 14 by its pack alias");
            // conflicting values: "1" on any name wins, the other value is reported
            var c = Read("TC_DEAD_CAMERA_DISABLE", "0", "COOP_PACK_DEAD_CAMERA_DISABLE", "1");
            TestContext.True(c.Module(2).Off && c.Module(2).By == "COOP_PACK_DEAD_CAMERA_DISABLE", "an alias 1 wins over a canonical 0");
            NoteContains(c, "TC_DEAD_CAMERA_DISABLE=0 ignored: only the value 1 switches a module off");
            var d = Read("TC_DEAD_CAMERA_DISABLE", "1", "COOP_PACK_DEAD_CAMERA_DISABLE", "0");
            TestContext.True(d.Module(2).Off && d.Module(2).By == "TC_DEAD_CAMERA_DISABLE", "a canonical 1 wins over an alias 0");
            NoteContains(d, "COOP_PACK_DEAD_CAMERA_DISABLE=0 ignored");
            // only the exact value "1"
            foreach (var v in new[] { "true", "yes", "01", " 1", "1 ", "2", "on", "１" })
            {
                var e = Read("TC_FLINT_DISABLE", v);
                TestContext.True(!e.IsOff(6), "value '" + v + "' does not switch a module off");
                TestContext.Equal(1, e.Notes.Count, "one note for value '" + v + "'");
            }

            var f = Read("TC_FLINT_DISABLE", "x\u0001y");
            NoteContains(f, "TC_FLINT_DISABLE=x?y ignored");
            var g = Read("TC_FLINT_DISABLE", new string('A', 100));
            NoteContains(g, "TC_FLINT_DISABLE=" + new string('A', 64) + "... ignored");
        }

        public static void TestAllModulesSwitch(TestContext ctx)
        {
            var a = Read("COOP_PACK_DISABLE", "1");
            TestContext.True(a.AllOff && a.AllOffBy == "COOP_PACK_DISABLE", "all off by the alias");
            TestContext.Equal("all modules switched off by COOP_PACK_DISABLE (alias of TC_MODULES_DISABLE)", a.AllOffLine, "all-off line (alias)");
            TestContext.Equal(0, OffRows(a).Length, "rows keep their own switch state");
            var b = Read("TC_MODULES_DISABLE", "1", "COOP_PACK_DISABLE", "1");
            TestContext.Equal("all modules switched off by TC_MODULES_DISABLE", b.AllOffLine, "all-off line (canonical first)");
            var c = Read("TC_MODULES_DISABLE", "0");
            TestContext.True(!c.AllOff, "TC_MODULES_DISABLE=0 is not off");
            NoteContains(c, "TC_MODULES_DISABLE=0 ignored: only the value 1 switches all modules off");
            var d = Read("TC_PATCH_COUNTERS_DISABLE", "1");
            TestContext.True(d.CountersDisabled && d.Notes.Count == 0, "TC_PATCH_COUNTERS_DISABLE=1");
            var e = Read("TC_PATCH_COUNTERS_DISABLE", "yes");
            TestContext.True(!e.CountersDisabled, "counters stay on for another value");
            NoteContains(e, "TC_PATCH_COUNTERS_DISABLE=yes ignored");
        }

        public static void TestRetiredAndVersionNotes(TestContext ctx)
        {
            var s = Read("COOP_PACK_SHARED_PROXY_DISABLE", "1", "COOP_QA_OPT_T3_SYMBOLIC", "1", "COOP_LOBBY_VERSION_DISABLE", "1");
            TestContext.Equal(0, OffRows(s).Length, "retired names switch nothing off");
            TestContext.Equal(string.Join(" | ", new[] { "COOP_PACK_SHARED_PROXY_DISABLE=1 ignored (retired)", "COOP_QA_OPT_T3_SYMBOLIC=1 ignored (retired)",
                "COOP_LOBBY_VERSION_DISABLE=1 accepted: VERSION removed (D-M1-13)" }), string.Join(" | ", s.Notes), "notes in order");
            // B2 review round 1 (mutant "version-note-any-value" survived): only the value 1 is the accepted VERSION switch
            foreach (var v in new[] { "0", "true", "1 ", "" })
                TestContext.True(!Read("COOP_LOBBY_VERSION_DISABLE", v).Notes.Any(n => n.Contains("VERSION removed", StringComparison.Ordinal)), "COOP_LOBBY_VERSION_DISABLE='" + v + "' gives no VERSION note");
        }

        // ---------------------------------------------------------------- Shared Loot (M2 BETA1 B4)
        // A player beta: on by default; off only with TC_SHARED_LOOT_DISABLE=1 or all modules off; never tied to COOP_PROBE.
        // The retired QA switch TC_QA_SHARED_LOOT changes nothing and is reported "ignored (retired)".
        public static void TestSharedLootBetaSwitch(TestContext ctx)
        {
            var s = Read();
            TestContext.True(s.SharedLootLobby && s.SharedLootOffBy == null && s.Notes.Count == 0, "on by default, no note");
            foreach (var probe in new[] { null, "0", "1" })
                foreach (var qa in new[] { null, "0", "1" })
                {
                    var pairs = new List<string>();
                    if (probe != null) pairs.AddRange(new[] { "COOP_PROBE", probe });
                    if (qa != null) pairs.AddRange(new[] { "TC_QA_SHARED_LOOT", qa });
                    string where = " with COOP_PROBE=" + (probe ?? "<unset>") + " TC_QA_SHARED_LOOT=" + (qa ?? "<unset>");
                    var p = Read(pairs.ToArray());
                    TestContext.True(p.SharedLootLobby && p.SharedLootOffBy == null, "offered" + where);
                    TestContext.Equal(qa == null ? "" : "TC_QA_SHARED_LOOT=" + qa + " ignored (retired)", string.Join(" | ", p.Notes), "notes" + where);
                    var k = Read(pairs.Concat(new[] { "TC_SHARED_LOOT_DISABLE", "1" }).ToArray());
                    TestContext.True(!k.SharedLootLobby && k.SharedLootOffBy == "TC_SHARED_LOOT_DISABLE", "kill switch wins" + where);
                    TestContext.Equal(p.Notes.Count, k.Notes.Count, "the kill switch adds no note" + where);
                }

            // only the exact value 1; any other value is reported
            foreach (var v in new[] { "0", "true", "yes", "01", " 1", "1 ", "2", "on" })
            {
                var e = Read("TC_SHARED_LOOT_DISABLE", v);
                TestContext.True(e.SharedLootLobby && e.SharedLootOffBy == null, "value '" + v + "' keeps Shared Loot on");
                TestContext.Equal("TC_SHARED_LOOT_DISABLE=" + v + " ignored: only the value 1 switches Shared Loot off", string.Join(" | ", e.Notes), "the note for '" + v + "'");
            }

            // all modules off: Shared Loot too, named by the all-off switch; the kill switch is named before it
            var all = Read("COOP_PACK_DISABLE", "1");
            TestContext.True(!all.SharedLootLobby && all.SharedLootOffBy == "COOP_PACK_DISABLE", "all modules off");
            var both = Read("TC_MODULES_DISABLE", "1", "TC_SHARED_LOOT_DISABLE", "1");
            TestContext.True(!both.SharedLootLobby && both.SharedLootOffBy == "TC_SHARED_LOOT_DISABLE", "kill switch named first");
            // the kill switch is no module switch and leaves Difficulty alone
            var kill = Read("TC_SHARED_LOOT_DISABLE", "1");
            TestContext.True(OffRows(kill).Length == 0 && !kill.AllOff && !kill.DifficultyOff && !kill.Probe, "the kill switch switches nothing else");
        }

        // M2 BETA1 B4: the 1.0.2 launcher (its launch profiles) strips these names from the game's
        // environment (its Strip pattern, IgnoreCase; RuntimeOverrides strips CORECLR_/COR_/COMPlus_/DOTNET_ unless fixed).
        // Every switch table name is checked against both: the kill switch and every canonical name must reach the game,
        // COOP_PROBE and the retired QA name must not, so a player launch offers Shared Loot.
        internal const string LauncherStrip = "^(DCCM_|CORE_ROOT$|CORE_NATIVE_ROOT$|CORE_CURRENT_NATIVE_ROOT$|GAME_ROOT$|SAVE_ROOT$|CORE_(LOGS|CONFIG|CACHE|DATA|MODS|PLUGINS)$|ModRoot_|DOTNET_(STARTUP_HOOKS|ADDITIONAL_DEPS)$|COOP_(PROBE|AUDIT|QA_|STEAM_INVITE_|NATURAL_RUNE_|SYNC_DISABLE_)|COOP_.*_QA$|COOP_STEAM_BOOTSTRAP_QA$|COOP_SESSION_RECORD$|TC_.*QA|TC_PATCH_COUNTERS_DISABLE$)";
        internal const string LauncherRuntimeOverrides = "^(CORECLR_|COR_|COMPlus_|DOTNET_)";

        public static void TestSharedLootSurvivesLauncherStrip(TestContext ctx)
        {
            var strip = new Regex(LauncherStrip, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var runtime = new Regex(LauncherRuntimeOverrides, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            bool Reaches(string name) => !strip.IsMatch(name) && !runtime.IsMatch(name);
            TestContext.True(Reaches("TC_SHARED_LOOT_DISABLE"), "the kill switch reaches the game");
            TestContext.True(!Reaches("COOP_PROBE") && !Reaches("TC_QA_SHARED_LOOT"), "COOP_PROBE and TC_QA_SHARED_LOOT are stripped");
            foreach (var line in SwitchTable.Describe())
            {
                var c = line.Split('\t');
                if (c[0] == "canonical" && c[2] != "TC_PATCH_COUNTERS_DISABLE")
                    TestContext.True(Reaches(c[2]), "canonical " + c[2] + " reaches the game");
                if (c[0] == "qa")
                    TestContext.True(!Reaches(c[2]), "QA name " + c[2] + " is stripped");
            }

            // a player environment: every declared name set to 1 except the kill switch, then the launcher's strip
            var env = SwitchTable.Describe().Select(l => l.Split('\t')).Where(c => c[0] != "innerPrefix" && c[0] != "canonical" && c[0] != "alias")
                .ToDictionary(c => c[2], c => "1", StringComparer.Ordinal);
            var player = SwitchTable.Read(n => env.TryGetValue(n, out var v) && Reaches(n) ? v : null);
            TestContext.True(player.SharedLootLobby && !player.Probe, "the launcher environment offers Shared Loot without COOP_PROBE");
            env["TC_SHARED_LOOT_DISABLE"] = "1";
            var off = SwitchTable.Read(n => env.TryGetValue(n, out var v) && Reaches(n) ? v : null);
            TestContext.True(!off.SharedLootLobby && off.SharedLootOffBy == "TC_SHARED_LOOT_DISABLE", "the kill switch survives the launcher");
        }

        // NET13 AUD4: one line names every inner setting of row "-" that is set, with the value the game really uses.
        public static void TestExperimentsLine(TestContext ctx)
        {
            TestContext.True(Read().Experiments == null, "nothing set, no line");
            TestContext.True(Read("TC_SEND_COALESCE", "", "TC_GUIDE_DISABLE", "1", "COOP_FRAME_STATS", "1").Experiments == null,
                "an empty value, a module switch and a part's own setting are no experiments");
            TestContext.Equal("experiments: TC_PLAYOUT_VARIANT=B TC_MOB_FLYER_ALPHA=1",
                Read("TC_MOB_FLYER_ALPHA", "1", "TC_PLAYOUT_VARIANT", "B").Experiments, "values in table order");
            TestContext.Equal("experiments: TC_PLAYOUT_VARIANT=A (b ignored) TC_MOB_FLYER_ALPHA=0 (true ignored)",
                Read("TC_MOB_FLYER_ALPHA", "true", "TC_PLAYOUT_VARIANT", "b").Experiments, "unrecognised values name the default in effect");
            TestContext.Equal("experiments: TC_SEND_COALESCE=0", Read("TC_SEND_COALESCE", "0").Experiments, "the default written out");
            TestContext.Equal("experiments: TC_PLAYOUT_VARIANT=A", Read("TC_PLAYOUT_VARIANT", "A").Experiments, "control arm");
            TestContext.Equal("experiments: TC_HELD_HIT_MAX_MS=1000", Read("TC_HELD_HIT_MAX_MS", "1").Experiments, "1 is the one-second trial");
            TestContext.Equal("experiments: TC_HELD_HIT_MAX_MS=1250", Read("TC_HELD_HIT_MAX_MS", "1250").Experiments, "milliseconds");
            TestContext.Equal("experiments: TC_HELD_HIT_MAX_MS=0 (-5 ignored)", Read("TC_HELD_HIT_MAX_MS", "-5").Experiments, "bad number");
            TestContext.Equal("experiments: TC_MOB_PREDICTION_DISABLE=1 TC_MOB_HOST_CLOCK=0 (1 ignored)",
                Read("TC_MOB_HOST_CLOCK", "1", "TC_MOB_PREDICTION_DISABLE", "1").Experiments, "the host clock needs prediction");
            TestContext.Equal("experiments: TC_SPECTATE_FOLLOW=1 TC_PARTNER_BODY_PHYSICS_DISABLE=1",
                Read("TC_SPECTATE_FOLLOW", "1", "TC_PARTNER_BODY_PHYSICS_DISABLE", "1").Experiments, "the two settings with their own section");
            TestContext.Equal(0, Read("TC_PLAYOUT_VARIANT", "b").Notes.Count, "the notes of the module switches stay as they are");
            TestContext.True(Read("TC_MODULES_DISABLE", "1", "TC_MOB_FLYER_ALPHA", "1").Experiments != null, "also with all modules off");
            // Every inner name of row "-" is covered. A new one cannot be forgotten.
            foreach (var name in SwitchTable.Describe().Select(l => l.Split('\t')).Where(c => c[0] == "inner" && c[1] == "-").Select(c => c[2]))
                TestContext.Equal("experiments: " + name + "=" + (name switch { "TC_PLAYOUT_VARIANT" => "A (1 ignored)", "TC_HELD_HIT_MAX_MS" => "1000", _ => "1" }),
                    Read(name, "1").Experiments, "value of " + name);
        }

        // ---------------------------------------------------------------- QA switches (D-M1-10)

        public static void TestQaActsOnlyWithProbe(TestContext ctx)
        {
            var qa = new[] { "TC_QA_MODULE_FAIL_AFTER", "CoopSyncFixes", "TC_QA_FAULT", "CoopBossOutroFix@frame", "TC_QA_STALL", "p2.select.enter:4000" };
            foreach (var probe in new[] { null, "0", "true", "1 " })
            {
                var pairs = probe == null ? qa : qa.Concat(new[] { "COOP_PROBE", probe }).ToArray();
                var s = Read(pairs);
                TestContext.True(!s.Probe && s.FailAfter == null && s.Fault == null && s.Stall == null, "nothing armed with COOP_PROBE=" + (probe ?? "<unset>"));
                TestContext.Equal(3, s.Notes.Count(n => n.EndsWith("ignored: COOP_PROBE is not 1 (QA switches act only in QA runs)", StringComparison.Ordinal)), "three QA notes with COOP_PROBE=" + (probe ?? "<unset>"));
            }

            var on = Read(qa.Concat(new[] { "COOP_PROBE", "1" }).ToArray());
            TestContext.True(on.Probe, "COOP_PROBE=1");
            TestContext.True(on.FailAfter != null && on.FailAfter.Part == "CoopSyncFixes" && on.FailAfter.Row == 19 && on.FailAfter.Name == "TC_QA_MODULE_FAIL_AFTER", "fail-after armed");
            TestContext.True(on.Fault != null && on.Fault.Part == "CoopBossOutroFix" && on.Fault.Row == 21 && on.Fault.Kind == QaFaultKind.Frame && on.Fault.Gate == null, "frame fault armed");
            TestContext.True(on.Stall != null && on.Stall.Step == "p2.select.enter" && on.Stall.Milliseconds == 4000, "stall armed");
            TestContext.Equal(string.Join(" | ", new[] { "QA armed: TC_QA_MODULE_FAIL_AFTER=CoopSyncFixes", "QA armed: TC_QA_FAULT=CoopBossOutroFix@frame",
                "QA armed: TC_QA_STALL=p2.select.enter:4000 (sleeps once, at the first mark of that step)" }), string.Join(" | ", on.Notes), "armed lines");
            TestContext.Equal(0, OffRows(on).Length, "QA switches switch no module off");
        }

        public static void TestGuideKillSwitch(TestContext ctx)
        {
            const int row = (int)ModuleId.CoopGuide;
            var unset = Read();
            TestContext.True(!unset.Module(row).Off && unset.Notes.Count == 0, "guide is enabled by default");
            var invalid = Read("TC_GUIDE_DISABLE", "true");
            TestContext.True(!invalid.Module(row).Off, "a non-1 kill switch leaves the guide enabled");
            TestContext.Equal("TC_GUIDE_DISABLE=true ignored: only the value 1 switches a module off",
                string.Join(" | ", invalid.Notes), "one invalid-value note");
            var off = Read("TC_GUIDE_DISABLE", "1");
            TestContext.True(off.Module(row).Off && off.Notes.Count == 0, "exact kill switch disables the guide");
        }

        public static void TestQaGuideRequiresListedRow(TestContext ctx)
        {
            const string unlisted = " ignored: CoopGuide is not listed for this run";
            var on = Read("COOP_PROBE", "1", "TC_QA_MODULE_FAIL_AFTER", "CoopGuide", "TC_QA_FAULT", "CoopGuide@frame");
            TestContext.True(on.FailAfter?.Row == (int)ModuleId.CoopGuide && on.Fault?.Row == (int)ModuleId.CoopGuide,
                "guide accepts both QA switches by default");
            TestContext.Equal(2, on.Notes.Count(n => n.StartsWith("QA armed: ", StringComparison.Ordinal)), "both armed notes");

            var omitted = SwitchTable.Read(n => n switch
            {
                "COOP_PROBE" => "1",
                "COOP_QA_PACK_FAIL_AFTER" => "CoopGuide",
                "TC_QA_FAULT" => "CoopGuide@gate:CoopGuide.Test",
                _ => null,
            }, null, includeGuide: false);
            TestContext.True(omitted.FailAfter == null && omitted.Fault == null, "an explicitly omitted row arms neither QA switch");
            TestContext.Equal("COOP_QA_PACK_FAIL_AFTER=CoopGuide" + unlisted + " | TC_QA_FAULT=CoopGuide@gate:CoopGuide.Test" + unlisted,
                string.Join(" | ", omitted.Notes), "one ignored note per QA switch");
        }

        // M1 B3a (gap G2-B3-4, mutant qa-alias-no-probe): the alias COOP_QA_PACK_FAIL_AFTER alone arms nothing without
        // COOP_PROBE=1 either (verify-b2-platform-r2/adv/AdvR2Tests.cs TestQaAliasOnlyWithProbe)
        public static void TestQaAliasOnlyWithProbe(TestContext ctx)
        {
            foreach (var probe in new[] { null, "0", "true" })
            {
                var pairs = probe == null ? new[] { "COOP_QA_PACK_FAIL_AFTER", "CoopLobby" } : new[] { "COOP_QA_PACK_FAIL_AFTER", "CoopLobby", "COOP_PROBE", probe };
                var s = Read(pairs);
                TestContext.True(s.FailAfter == null, "alias not armed with COOP_PROBE=" + (probe ?? "<unset>"));
                TestContext.Equal("COOP_QA_PACK_FAIL_AFTER=CoopLobby ignored: COOP_PROBE is not 1 (QA switches act only in QA runs)", string.Join(" | ", s.Notes),
                    "the one note with COOP_PROBE=" + (probe ?? "<unset>"));
            }

            var on = Read("COOP_QA_PACK_FAIL_AFTER", "CoopLobby", "COOP_PROBE", "1");
            TestContext.True(on.FailAfter != null && on.FailAfter.Name == "COOP_QA_PACK_FAIL_AFTER" && on.FailAfter.Row == 10, "the alias arms with COOP_PROBE=1");
        }

        public static void TestQaFailAfterAliasAndPrecedence(TestContext ctx)
        {
            var a = Read("COOP_PROBE", "1", "COOP_QA_PACK_FAIL_AFTER", "CoopLobby");
            TestContext.True(a.FailAfter != null && a.FailAfter.Part == "CoopLobby" && a.FailAfter.Row == 10 && a.FailAfter.Name == "COOP_QA_PACK_FAIL_AFTER", "the alias arms it");
            NoteContains(a, "QA armed: COOP_QA_PACK_FAIL_AFTER=CoopLobby (alias of TC_QA_MODULE_FAIL_AFTER)");
            var b = Read("COOP_PROBE", "1", "COOP_QA_PACK_FAIL_AFTER", "CoopLobby", "TC_QA_MODULE_FAIL_AFTER", "CoopPartyHud");
            TestContext.True(b.FailAfter != null && b.FailAfter.Part == "CoopPartyHud" && b.FailAfter.Name == "TC_QA_MODULE_FAIL_AFTER", "canonical wins over a different alias value");
            NoteContains(b, "COOP_QA_PACK_FAIL_AFTER=CoopLobby ignored: TC_QA_MODULE_FAIL_AFTER=CoopPartyHud takes precedence");
            var c = Read("COOP_PROBE", "1", "COOP_QA_PACK_FAIL_AFTER", "CoopLobby", "TC_QA_MODULE_FAIL_AFTER", "CoopLobby");
            TestContext.Equal(1, c.Notes.Count, "same value on both names: one armed line, no conflict");
            foreach (var bad in new[] { "coopsyncfixes", "CoopPack", "SyncFixes", "19", "CoopSyncFixes " })
            {
                var d = Read("COOP_PROBE", "1", "TC_QA_MODULE_FAIL_AFTER", bad);
                TestContext.True(d.FailAfter == null, "unknown part '" + bad + "' is not armed");
                NoteContains(d, "ignored: no module part has this name");
            }
        }

        public static void TestQaFaultSyntax(TestContext ctx)
        {
            var g = Read("COOP_PROBE", "1", "TC_QA_FAULT", "CoopPartyHud@gate:CoopPartyHudRules.Gate");
            TestContext.True(g.Fault != null && g.Fault.Kind == QaFaultKind.Gate && g.Fault.Gate == "CoopPartyHudRules.Gate" && g.Fault.Row == 28, "gate fault");
            var i = Read("COOP_PROBE", "1", "TC_QA_FAULT", "CoopShrineDeathFix@gameinit");
            TestContext.True(i.Fault != null && i.Fault.Kind == QaFaultKind.GameInit && i.Fault.Row == 16, "game-init fault");
            foreach (var bad in new[] { "CoopBossOutroFix", "CoopBossOutroFix@", "@frame", "CoopBossOutroFix@Frame", "CoopBossOutroFix@frame ", "Nope@frame",
                                        "CoopPartyHud@gate:", "CoopPartyHud@gate:1x", "CoopPartyHud@gate:a b", "CoopPartyHud@gate:" + new string('a', 62), "CoopPartyHud@tick" })
            {
                var s = Read("COOP_PROBE", "1", "TC_QA_FAULT", bad);
                TestContext.True(s.Fault == null, "'" + bad + "' is not armed");
                NoteContains(s, "TC_QA_FAULT=");
            }
        }

        public static void TestQaStallSyntax(TestContext ctx)
        {
            var max = Read("COOP_PROBE", "1", "TC_QA_STALL", "p14.hit.forward:300000");
            TestContext.True(max.Stall != null && max.Stall.Milliseconds == 300000 && max.Stall.Step == "p14.hit.forward", "300000 ms is the bound");
            var one = Read("COOP_PROBE", "1", "TC_QA_STALL", "p1.pin.target:1");
            TestContext.True(one.Stall != null && one.Stall.Milliseconds == 1, "1 ms");
            foreach (var bad in new[] { "p2.select.enter", "p2.select.enter:", "p2.select.enter:0", "p2.select.enter:-5", "p2.select.enter:300001",
                                        "p2.select.enter:4000ms", "p2.select.enter: 4000", "P2.select.enter:4000", "p2.unknown.step:4000",
                                        "CoopDeadCameraFix:4000", ":4000", "p2.select.enter:99999999999" })
            {
                var s = Read("COOP_PROBE", "1", "TC_QA_STALL", bad);
                TestContext.True(s.Stall == null, "'" + bad + "' is not armed");
                NoteContains(s, "TC_QA_STALL=");
            }
        }

        public static void TestSnapshotIsReadOnce(TestContext ctx)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["TC_DIAG_DISABLE"] = "1" };
            var asked = new List<string>();
            var s = SwitchTable.Read(n => { asked.Add(n); return env.TryGetValue(n, out var v) ? v : null; });
            env["TC_DIAG_DISABLE"] = "0";
            env["TC_FRAME_DISABLE"] = "1";
            TestContext.True(s.IsOff(3) && !s.IsOff(7), "the snapshot does not follow later changes");
            TestContext.Equal(asked.Count, asked.Distinct(StringComparer.Ordinal).Count(), "each name read once");
            foreach (var r in SwitchTable.Rows)
                foreach (var inner in r.Inner)
                    TestContext.True(inner == "COOP_LOBBY_VERSION_DISABLE" || !asked.Contains(inner), "inner name " + inner + " is not read by the table");
            bool threw = false;
            try { s.Module(32); } catch (ArgumentOutOfRangeException) { threw = true; }
            TestContext.True(threw, "Module(32) throws");
            threw = false;
            try { s.Module(0); } catch (ArgumentOutOfRangeException) { threw = true; }
            TestContext.True(threw, "Module(0) throws");
        }

        // M1 B3b (gap G2-B3-2): with the module table's events, @frame arms only a frame row and @gameinit only the game-init
        // row; any other module gets a note and nothing is armed; @gate is never refused by the events
        public static void TestQaFaultFitsTheModuleEvents(TestContext ctx)
        {
            Func<int, QaFaultKind, bool> fits = (row, kind) => kind == QaFaultKind.Gate ||
                (kind == QaFaultKind.Frame ? ModuleTable.Rows[row - 1].Events == ModuleEvents.Frame : ModuleTable.Rows[row - 1].Events == ModuleEvents.GameInit);
            SwitchSnapshot R(string v) => SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? v : null, fits);
            var frame = R("CoopBossOutroFix@frame");
            TestContext.True(frame.Fault != null && frame.Fault.Kind == QaFaultKind.Frame && frame.Notes.Contains("QA armed: TC_QA_FAULT=CoopBossOutroFix@frame"), "a frame row takes @frame");
            var notFrame = R("CoopDiag@frame");
            TestContext.True(notFrame.Fault == null && notFrame.Notes.Count == 1 && notFrame.Notes[0] == "TC_QA_FAULT=CoopDiag@frame ignored: CoopDiag has no frame forwarding", "@frame refused: " + string.Join("|", notFrame.Notes));
            var init = R("CoopShrineDeathFix@gameinit");
            TestContext.True(init.Fault != null && init.Fault.Kind == QaFaultKind.GameInit, "the game-init row takes @gameinit");
            var notInit = R("CoopSyncFixes@gameinit");
            TestContext.True(notInit.Fault == null && notInit.Notes.Count == 1 && notInit.Notes[0] == "TC_QA_FAULT=CoopSyncFixes@gameinit ignored: CoopSyncFixes has no game-init event", "@gameinit refused: " + string.Join("|", notInit.Notes));
            var gate = R("CoopDiag@gate:ready");
            TestContext.True(gate.Fault != null && gate.Fault.Kind == QaFaultKind.Gate && gate.Fault.Row == 3, "@gate is not refused");
            var plain = SwitchTable.Read(n => n == "COOP_PROBE" ? "1" : n == "TC_QA_FAULT" ? "CoopDiag@frame" : null);
            TestContext.True(plain.Fault != null, "Read without the events (B2 form) still arms it");
        }
    }
}
