// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Legacy guard (project plan section 6, V6) and the start-up verifier decisions (gate G8 run-time half).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using TwinCells.Startup;

namespace TwinCells.Tests.Offline
{
    public static class GuardTests
    {
        private const string Mods = @"fixture\coremod\mods\";

        private static ModFolderFacts Folder(string folder, string name, string[] assemblies, params string[] dependencies)
        {
            var json = "{ \"name\": \"" + name + "\", \"version\": \"1\", \"type\": \"mod\", \"assemblies\": [" +
                       string.Join(", ", assemblies.Select(a => "\"" + a + "\"")) + "], \"dependencies\": [" +
                       string.Join(", ", dependencies.Select(d => "\"" + d + "\"")) + "] }";
            return ModFolderFacts.Parse(Mods + folder, json);
        }

        private static LoadedAssemblyFacts Asm(string name, params string[] references) => new LoadedAssemblyFacts(name, references);

        private static readonly LoadedAssemblyFacts[] Host = { Asm("TwinCells", "ModCore", "GameProxy"), Asm("ModCore"), Asm("GameProxy"), Asm("Serilog") };

        public static void TestDetectByModinfoAndAssemblies(TestContext ctx)
        {
            var own = Folder("TwinCells", "TwinCells", new[] { "TwinCells.dll" });
            TestContext.SameItems(Array.Empty<string>(),
                LegacyGuard.Detect(new[] { own, Folder("LocalSaveIsolation", "LocalSaveIsolation", new[] { "LocalSaveIsolation.dll" }) }, Host, own.Path, "TwinCells"),
                "Twin Cells alone (plus an unrelated mod)");
            TestContext.SameItems(new[] { "DeadCellsMultiplayerMod" },
                LegacyGuard.Detect(new[] { own, Folder("DeadCellsMultiplayerMod", "DeadCellsMultiplayerMod", new[] { "DeadCellsMultiplayerMod.dll" }) }, null, own.Path, "TwinCells"),
                "base mod folder (modinfo name)");
            TestContext.SameItems(new[] { "cooppack" }, LegacyGuard.Detect(new[] { Folder("cooppack", "coopPACK", new[] { "x.dll" }) }, null, null, null), "case-insensitive modinfo name");
            TestContext.SameItems(new[] { "CoopTwinCells" }, LegacyGuard.Detect(null, new[] { Asm("CoopTwinCells") }, null, "TwinCells"), "loaded assembly only (renamed folder)");
            TestContext.SameItems(Array.Empty<string>(),
                LegacyGuard.Detect(new[] { ModFolderFacts.Parse(Mods + "DeadCellsMultiplayerMod", "{ not json"), ModFolderFacts.Parse(Mods + "CoopPack", null) }, null, null, null),
                "unreadable modinfo is not proof of a legacy mod (DCCM skips it too)");
            var all = LegacyGuard.Detect(
                new[] { Folder("CoopTwinCells", "CoopTwinCells", new[] { "CoopTwinCells.dll" }), Folder("CoopPack", "CoopPack", new[] { "CoopPack.dll" }),
                        Folder("DeadCellsMultiplayerMod", "DeadCellsMultiplayerMod", new[] { "DeadCellsMultiplayerMod.dll" }) },
                new[] { Asm("CoopPack"), Asm("DeadCellsMultiplayerMod") }, null, "TwinCells");
            TestContext.Equal("DeadCellsMultiplayerMod, CoopPack, CoopTwinCells", LegacyGuard.JoinNames(all), "all three, fixed order, once each");
            TestContext.SameItems(Array.Empty<string>(), LegacyGuard.Detect(new ModFolderFacts?[] { null }, new LoadedAssemblyFacts?[] { null, Asm(" ") }, null, null), "blank input ignored");
        }

        public static void TestOwnInstallInLegacyNamedFolderIsNotDetected(TestContext ctx)
        {
            // Review R1-2: Twin Cells copied over an old folder. DCCM loads only what our modinfo lists; nothing legacy runs.
            foreach (var oldName in new[] { "DeadCellsMultiplayerMod", "CoopPack", "CoopTwinCells" })
            {
                var own = Folder(oldName, "TwinCells", new[] { "TwinCells.dll" });
                TestContext.SameItems(Array.Empty<string>(), LegacyGuard.Detect(new[] { own }, Host, own.Path, "TwinCells"), "own install in folder " + oldName);
                TestContext.SameItems(Array.Empty<string>(), LegacyGuard.Detect(new[] { own }, Host, null, "TwinCells"), "own install in folder " + oldName + " (own folder unknown)");
            }

            TestContext.SameItems(Array.Empty<string>(),
                LegacyGuard.Detect(new[] { Folder("DeadCellsMultiplayerMod", "DeadCellsMultiplayerMod", new[] { "DeadCellsMultiplayerMod.dll" }) }, null, Mods + @"DeadCellsMultiplayerMod\", null),
                "the folder TwinCells.dll was loaded from is never counted");
            TestContext.SameItems(new[] { "Foo" }, LegacyGuard.Detect(new[] { Folder("Foo", "DeadCellsMultiplayerMod", new[] { "DeadCellsMultiplayerMod.dll" }) }, null, null, null),
                "renamed folder with the base mod's modinfo");
            TestContext.SameItems(new[] { "Foo" }, LegacyGuard.Detect(new[] { Folder("Foo", "Bar", new[] { "CoopPack.dll" }) }, null, null, null),
                "renamed mod that lists a guarded assembly");
            TestContext.SameItems(new[] { "DeadCellsMultiplayerMod" },
                LegacyGuard.Detect(null, new[] { Asm("DeadCellsMultiplayerMod", "ModCore") }, null, "TwinCells"), "base mod assembly loaded from a renamed or extra folder");
        }

        public static void TestCoopFixModsBuiltOnTheBaseModAreDetected(TestContext ctx)
        {
            // Review R2-3: the standalone fix mods depend on the base mod; removing only the base mod leaves them broken.
            TestContext.SameItems(new[] { "MyFix" }, LegacyGuard.Detect(new[] { Folder("MyFix", "MyFix", new[] { "MyFix.dll" }, "DeadCellsMultiplayerMod") }, null, null, null),
                "unknown mod with a modinfo dependency on the base mod");
            TestContext.SameItems(new[] { "Fix2" }, LegacyGuard.Detect(new[] { Folder("Fix2", "Fix2", new[] { "Fix2.dll" }, "coopsyncfixes") }, null, null, null),
                "dependency on CoopSyncFixes, any case");
            TestContext.SameItems(new[] { "SomeFix" }, LegacyGuard.Detect(null, new[] { Asm("SomeFix", "ModCore", "DeadCellsMultiplayerMod") }, null, "TwinCells"),
                "loaded assembly that references the base mod (unresolved reference still counts)");
            TestContext.SameItems(new[] { "CoopFlintFix" }, LegacyGuard.Detect(new[] { Folder("CoopFlintFix", "CoopFlintFix", new[] { "CoopFlintFix.dll" }) }, null, null, null),
                "known Alpha1 fix mod by name, even without the dependency");
            var folder = Folder("CoopSteamInviteFix", "CoopSteamInviteFix", new[] { "CoopSteamInviteWorker.dll", "CoopSteamInviteFix.dll" }, "DeadCellsMultiplayerMod");
            TestContext.SameItems(new[] { "CoopSteamInviteFix" },
                LegacyGuard.Detect(new[] { folder }, new[] { Asm("CoopSteamInviteWorker"), Asm("CoopSteamInviteFix", "DeadCellsMultiplayerMod") }, null, "TwinCells"),
                "a legacy folder's own assemblies are named once, by the folder");
            TestContext.SameItems(Array.Empty<string>(), LegacyGuard.Detect(null, new[] { Asm("TwinCells", "DeadCellsMultiplayerMod") }, null, "TwinCells"),
                "Twin Cells' own assembly is never counted");
            var many = new[] { "DeadCellsMultiplayerMod", "CoopSyncFixes", "CoopFlintFix", "CoopProbe", "CoopShrineFix" };
            TestContext.Equal("Twin Cells is off: remove DeadCellsMultiplayerMod, CoopSyncFixes, CoopFlintFix (+2)", LegacyGuard.LegacyNoticeLabel(many, false), "label names three, then a count");
            TestContext.True(LegacyGuard.LegacyNoticeHelp(many, false).Contains("CoopProbe, CoopShrineFix"), "help names all");
        }

        public static void TestNoticeTexts(TestContext ctx)
        {
            var names = new[] { "DeadCellsMultiplayerMod", "CoopPack" };
            TestContext.True(LegacyGuard.LegacyNoticeLabel(names, false).Contains("DeadCellsMultiplayerMod, CoopPack"), "EN label names the folders");
            TestContext.True(LegacyGuard.LegacyNoticeLabel(names, true).Contains("DeadCellsMultiplayerMod, CoopPack"), "RU label names the folders");
            TestContext.True(LegacyGuard.LegacyNoticeLabel(names, true).StartsWith("Twin Cells выключена", StringComparison.Ordinal), "RU label");
            TestContext.True(LegacyGuard.LegacyNoticeHelp(names, false).Contains("coremod/mods"), "EN help says where");
            TestContext.True(LegacyGuard.VerifierNoticeHelp("hlboot.dat sha256 X", true).Contains("hlboot.dat sha256 X"), "verifier help carries the summary");
            foreach (var s in new[] { LegacyGuard.LegacyNoticeLabel(names, true), LegacyGuard.LegacyNoticeHelp(names, true), LegacyGuard.VerifierNoticeLabel(true),
                         LegacyGuard.LegacyNoticeHelp(names, false), LegacyGuard.VerifierNoticeLabel(false) })
                TestContext.True(s.IndexOfAny(new[] { '—', '…', ' ', '“', '”', '«', '»' }) < 0, "no glyph outside the game fonts: " + s);
        }

        public static void TestAuditHostIsDetected(TestContext ctx)
        {
            // The audit host copy has the base mod and the Alpha1 parts installed: Twin Cells next to them must stay off.
            var dir = ctx.Need("AuditModsDir");
            var folders = Directory.EnumerateDirectories(dir)
                .Where(d => File.Exists(Path.Combine(d, "modinfo.json")))
                .Select(d => ModFolderFacts.Parse(d, File.ReadAllText(Path.Combine(d, "modinfo.json"))))
                .ToArray();
            var found = LegacyGuard.Detect(folders, null, null, "TwinCells");
            TestContext.True(found.Contains("DeadCellsMultiplayerMod"), "base mod detected on the audit host (" + folders.Length + " mod folders)");
            // Every mod there that depends on the base mod is named too (review R2-3); unrelated mods are not.
            foreach (var f in folders)
            {
                var dependsOnBase = f.Dependencies.Contains("DeadCellsMultiplayerMod", StringComparer.OrdinalIgnoreCase);
                if (dependsOnBase)
                    TestContext.True(found.Contains(f.FolderName), "fix mod " + f.FolderName + " detected");
                if (!dependsOnBase && f.Name != "DeadCellsMultiplayerMod" && Array.IndexOf(TwinCells.Compat.LegacyNames.GuardedMods, f.Name) < 0)
                    TestContext.True(!found.Contains(f.FolderName), "unrelated mod " + f.FolderName + " not detected");
            }

            ctx.Note("audit host (" + found.Count + "): " + LegacyGuard.JoinNames(found));
        }

        public static void TestHlbootDecision(TestContext ctx)
        {
            TestContext.True(EnvironmentPins.CheckHlboot(EnvironmentPins.HlbootSha384, EnvironmentPins.HlbootSha256, out _), "both match");
            TestContext.True(EnvironmentPins.CheckHlboot(EnvironmentPins.HlbootSha384.ToLowerInvariant(), null, out _), "loaded only (file absent), case-insensitive");
            TestContext.True(EnvironmentPins.CheckHlboot(null, EnvironmentPins.HlbootSha256, out _), "file only (DCCM gave no hash)");
            TestContext.True(!EnvironmentPins.CheckHlboot(null, null, out var p0) && p0.Contains("no hash"), "nothing available fails closed");
            TestContext.True(!EnvironmentPins.CheckHlboot(new string('A', 96), EnvironmentPins.HlbootSha256, out var p1) && p1.Contains("sha384"), "other game code");
            TestContext.True(!EnvironmentPins.CheckHlboot(EnvironmentPins.HlbootSha384, new string('B', 64), out var p2) && p2.Contains("hlboot.dat"), "other hlboot.dat");
        }

        public static void TestDccmDecision(TestContext ctx)
        {
            var ok = EnvironmentPins.Generators.ToDictionary(p => p.Key, p => (string?)p.Value, StringComparer.OrdinalIgnoreCase);
            TestContext.Equal(0, EnvironmentPins.CheckDccm(new Version(35, 13, 5, 0), ok).Count, "DCCM 35.13.5 with the pinned generators");
            TestContext.Equal(1, EnvironmentPins.CheckDccm(new Version(35, 12, 10, 0), ok).Count, "older DCCM");
            var changed = new Dictionary<string, string?>(ok, StringComparer.OrdinalIgnoreCase) { ["Mono.Cecil.dll"] = new string('C', 64) };
            TestContext.True(EnvironmentPins.CheckDccm(new Version(35, 13, 5, 0), changed).Single().StartsWith("Mono.Cecil.dll sha256", StringComparison.Ordinal), "changed generator");
            var missing = new Dictionary<string, string?>(ok, StringComparer.OrdinalIgnoreCase) { ["HaxeProxy.dll"] = null };
            TestContext.Equal("HaxeProxy.dll missing", EnvironmentPins.CheckDccm(new Version(35, 13, 5, 0), missing).Single(), "missing generator");
            TestContext.Equal(1, EnvironmentPins.CheckDccm(null, ok).Count, "unknown ModCore version");
        }

        private sealed class RefContext : AssemblyLoadContext
        {
            private readonly string dir;
            public RefContext(string dir) : base("twincells-offline-tests", true) { this.dir = dir; }
            protected override Assembly? Load(AssemblyName name)
            {
                var p = Path.Combine(dir, name.Name + ".dll");
                return File.Exists(p) ? LoadFromAssemblyPath(p) : null;
            }
        }

        public static void TestProxyMemberCheckAgainstRuntimeGameProxy(TestContext ctx)
        {
            var refDir = ctx.Need("RefDir");
            var list = ctx.Need("MemberList");
            var context = new RefContext(refDir);
            var proxy = context.LoadFromAssemblyPath(Path.Combine(refDir, "GameProxy.dll"));
            List<string> lines;
            using (var reader = new StreamReader(list))
                lines = ProxyMemberCheck.ReadLines(reader);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = ProxyMemberCheck.Check(proxy, lines);
            watch.Stop();
            TestContext.True(result.Ok, "committed list resolves in the runtime GameProxy (missing " + result.Missing.Count + ": " + string.Join(" | ", result.Missing.Take(3)) + ")");
            ctx.Note("checked=" + result.Checked + " types=" + result.Types + " methods=" + result.Methods + " fields=" + result.Fields + " in " + watch.ElapsedMilliseconds + " ms");

            // Seeded violations: each must be reported.
            var seeded = new List<string>(lines)
            {
                "T dc.en.NoSuchType",
                "M dc.en.Hero::noSuchMethod():System.Void",
                "M dc.pr.Hook_TitleScreen/orig_mainMenu::Invoke(dc.pr.TitleScreen,System.Int32):System.Void",
                "F dc.en.Hero::noSuchField:System.Int32",
                "X garbage",
            };
            var bad = ProxyMemberCheck.Check(proxy, seeded);
            TestContext.True(!bad.Ok, "seeded list fails");
            TestContext.Equal(4, bad.Missing.Count, "4 seeded missing members reported");
            TestContext.Equal(1, bad.Malformed.Count, "1 malformed line reported");
            TestContext.True(!ProxyMemberCheck.Check(proxy, new string[0]).Ok, "an empty list never passes");

            // M1 B3c (migration design 1.7): the owner column. The committed list was all core in B3 and passes with its owners.
            // M1 B5a: the first module-owned member arrives with part 1 (dc.h2d.Object::get_rotation, read only by
            // CorpseRotationPatch.AfterPin): every line has an owner column, core or the ModuleIds of built parts, and the
            // module-owned lines are exactly the ones whose owners are not core. M1 B5b: parts 3 Diag and 5 DownedAnchor add theirs
            // (CoopDiagSnapshot's GameProxy reads, DownedAnchorPatch's collision-grid reads). M1 B6a: parts 4 DialogPresence, 6 Flint, 8
            // Inventory and 9 Load are built too (the GameProxy members they read are all core: the list did not change). M1 B6b: parts
            // 11 MobRegistration, 12 Network, 13 Perf and 15 RuneDrop are built too; part 15 adds 7 lines of its own (owner RuneDrop:
            // ItemDrop get_icon, get_item, get_pickLocked, InventItemKind/Meta get_458752 and the types ItemDrop, InventItemKind/Meta, Icon).
            // M1 B7a: parts 21 BossOutro, 22 BossTarget, 23 BranchVisibility and 24 Combo are built too and add the GameProxy members
            // only they read (part 21's Hook_Behemoth, part 23's minimap, head and level reads, part 24's combo HUD and attack source).
            // M1 B7b: parts 26 Nameplate, 27 Pad and 29 ReviveCost are built too; parts 26 and 27 add the GameProxy members only they
            // read (part 26's label alpha and text box reads, part 27's three hook types, Options and Reflect reads; part 29's are core).
            // M1 B8a: parts 7 Frame and 10 Lobby are built too and add the GameProxy members only they read (part 7's HSprite.draw hook
            // type and colour vector reads, part 10's lobby view, title screen and text reads).
            // M1 B8b: parts 28 PartyHud and 30 TransitionGate are built too and add the GameProxy members only they read (part 28's
            // HUD text, graphics and stat reads, part 30's two setDoor hook types, NPC and door reads).
            // M1 B9a: parts 16 ShrineDeath and 17 Shrine are built too and add the GameProxy members only they read (part 16's
            // EliteShrine presentation hook type and mob readiness reads, part 17's shrine, room, marker and source-mob reads).
            // M1 B9b: part 25 DeathSound is built too and adds the GameProxy members only it reads (the Hook_AxeStatue hook type,
            // AxeStatue, Mob.playDamageSounds, Level.lAudio and its LevelAudio type; onDieDone is shared with parts 16 and 17).
            // M1 B10a: part 19 SyncFixes is built too and adds the GameProxy members only it reads (its native hook types, elevator,
            // door, secret-lever, transition and sprite reads; 40 more lines, some shared with other parts).
            // M1 B11-pre: part 20 Opt is built too and adds the GameProxy members only it reads (T3's stand-ins: Entity.canBeHit,
            // ModalPopUp.get_Class and _ModalPopUp.get_ME; VerifyT3Proxy's hero subclasses Beheaded and Richter; the hook delegate types are core).
            var built = new HashSet<string>(new[] { "CorpseRotation", "DeadCamera", "Diag", "DialogPresence", "DownedAnchor", "Flint", "Frame", "Inventory", "Load", "Lobby", "MobRegistration", "Network", "Perf", "Revive", "RuneDrop", "ShrineDeath", "Shrine", "SteamInvite", "SyncFixes", "Opt",
                                                    "BossOutro", "BossTarget", "BranchVisibility", "Combo", "DeathSound", "Nameplate", "Pad", "PartyHud", "ReviveCost", "TransitionGate", "CoopGuide", "SharedLoot" }, StringComparer.Ordinal);
            TestContext.True(lines.All(l => l.EndsWith("\tcore", StringComparison.Ordinal) ||
                                            (l.LastIndexOf('\t') > 0 && l.Substring(l.LastIndexOf('\t') + 1).Split(',').All(built.Contains))),
                             "every committed line has the owner column core or the ModuleIds of the built parts (B5a, B5b)");
            int moduleLines = lines.Count(l => !l.EndsWith("\tcore", StringComparison.Ordinal));
            TestContext.True(moduleLines >= 1, "at least one module-owned line from B5a on (part 1's dc.h2d.Object::get_rotation)");
            TestContext.True(result.CoreOk && result.Owned == lines.Count && result.ModuleOwned == moduleLines, "owned=" + result.Owned + " moduleOwned=" + result.ModuleOwned + " moduleLines=" + moduleLines);
            var owned = new List<string>(lines)
            {
                "M dc.en.Hero::noSuchMethod():System.Void\tShrine",
                "F dc.en.Hero::noSuchField:System.Int32\tShrineDeath,Shrine",
                "M dc.en.Hero::noSuchMethod2():System.Void\tcore",
                "T dc.en.NoSuchType",
            };
            var mixed = ProxyMemberCheck.Check(proxy, owned);
            TestContext.True(!mixed.Ok && !mixed.CoreOk, "a missing core member (or a line without an owner) blocks");
            TestContext.Equal(4, mixed.Missing.Count, "4 missing in all");
            TestContext.Equal(2, mixed.CoreMissing.Count, "the core line and the line without an owner column are core");
            TestContext.Equal(2, mixed.ModuleMissing["Shrine"], "Shrine owns two missing members");
            TestContext.Equal(1, mixed.ModuleMissing["ShrineDeath"], "ShrineDeath owns one");
            var modulesOnly = ProxyMemberCheck.Check(proxy, new List<string>(lines) { "M dc.en.Hero::noSuchMethod():System.Void\tShrine" });
            TestContext.True(modulesOnly.CoreOk && !modulesOnly.Ok && modulesOnly.ModuleMissing.Count == 1, "module-owned members only: Twin Cells may start (CoreOk), the module fails");
            foreach (var badOwner in new[] { "T dc.en.Hero\tcore,Shrine", "T dc.en.Hero\t9Shrine", "T dc.en.Hero\tShrine,Shrine", "T dc.en.Hero\tShr ine", "T dc.en.Hero\tShrine," })
            {
                var r = ProxyMemberCheck.Check(proxy, new[] { badOwner });
                TestContext.True(r.Malformed.Count == 1 && !r.CoreOk, "malformed owner column: " + badOwner.Replace("\t", "<TAB>"));
            }

            var member = ProxyMemberCheck.Member("M a::b():System.Void\tLobby,SyncFixes", out var owners);
            TestContext.True(member == "M a::b():System.Void" && owners != null && owners.SequenceEqual(new[] { "Lobby", "SyncFixes" }), "Member splits the owners");
            ProxyMemberCheck.Member("T a", out owners);
            TestContext.True(owners == null, "no owner column = core");
        }

        // M1 B3c (D-M1-08): the three DCCM framework file pins and the decision FileMatches uses (the pure half; G10 runs the
        // loaded-file half, G8 part 4c the pinned refs)
        public static void TestDccmFilePins(TestContext ctx)
        {
            TestContext.Equal(3, EnvironmentPins.PinnedFiles.Count, "three pinned files");
            TestContext.Equal(EnvironmentPins.HashlinkSharp207FC8DD, EnvironmentPins.PinOf("HashlinkSharp.dll"), "HashlinkSharp.dll");
            TestContext.Equal(EnvironmentPins.Harmony70E76478, EnvironmentPins.PinOf("0harmony.dll"), "0Harmony.dll, any case");
            TestContext.Equal(EnvironmentPins.ModCoreCommon0BCB0F33, EnvironmentPins.PinOf("ModCore.Common.dll"), "ModCore.Common.dll");
            TestContext.True(EnvironmentPins.PinOf("ModCore.dll") == null, "ModCore.dll is a generator pin, not a FileMatches file");
            TestContext.True(EnvironmentPins.HashlinkSharp207FC8DD.StartsWith("207FC8DD", StringComparison.Ordinal) && EnvironmentPins.Harmony70E76478.StartsWith("70E76478", StringComparison.Ordinal) &&
                             EnvironmentPins.ModCoreCommon0BCB0F33.StartsWith("0BCB0F33", StringComparison.Ordinal), "the names carry the first 8 hex digits");
            TestContext.True(EnvironmentPins.HashMatches("0Harmony.dll", EnvironmentPins.Harmony70E76478.ToLowerInvariant()), "a matching hash (any case)");
            TestContext.True(!EnvironmentPins.HashMatches("0Harmony.dll", EnvironmentPins.HashlinkSharp207FC8DD), "another file's hash");
            TestContext.True(!EnvironmentPins.HashMatches("0Harmony.dll", null) && !EnvironmentPins.HashMatches("0Harmony.dll", ""), "an absent file never matches");
            bool threw = false;
            try { EnvironmentPins.HashMatches("Other.dll", "00"); }
            catch (ArgumentException) { threw = true; }
            TestContext.True(threw, "a file without a pin throws");
            // the pinned refs of the build (RefDir: the DCCM 35.13.5 host DLLs) carry exactly these files
            var refDir = ctx.Need("RefDir");
            foreach (var pin in EnvironmentPins.PinnedFiles)
            {
                using var fs = File.OpenRead(Path.Combine(refDir, pin.Key));
                var hex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
                TestContext.True(EnvironmentPins.HashMatches(pin.Key, hex), pin.Key + " of RefDir is " + hex.Substring(0, 8));
            }
        }
    }
}
