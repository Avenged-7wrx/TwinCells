// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Start-up gate, run first thing in ModEntry.Initialize, before any hook or event receiver is installed:
//   1. legacy guard (LegacyGuard): the base mod, an Alpha2 build or a Coop fix mod built on the base mod installed
//      (by modinfo name, listed assemblies and dependencies, and by loaded assemblies; never by folder name);
//   2. environment verifier, gate G8 run-time half (EnvironmentPins, ProxyMemberCheck): hlboot, DCCM 35.13.5 and the
//      GameProxy members this build references.
// If either fails, Twin Cells fails closed: ModEntry installs no gameplay or network hooks, its DCCM event handlers
// return at once, and the only thing installed is one TitleScreen.mainMenu hook that appends one notice entry.
// Exactly what stays active in that state is listed in the M0b receipt (section "Legacy guard").
// M1 B3c (migration design 1.7): the member list carries an owner column. Only a missing member owned by core (or a malformed
// line, or an owner that names no module) blocks Twin Cells, as in M0; members owned only by modules are collected per
// module (ModuleProxyFailures) and handed to ModuleHost.Install, whose pre-pass fails exactly those modules ("<Part> <ver>
// failed: GameProxy members missing (<n>)"). The verify line adds " moduleMissing=<Module>:<n>,..." only when there are
// such members; with none (every line core, as in B3) it is the M0 text.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using dc.pr;
using HaxeProxy.Runtime;
using ModCore.Storage;
using ModCore.Utilities;
using Serilog;
using TwinCells.Compat;
using TwinCells.Identity;
using TwinCells.UI;

namespace TwinCells.Startup
{
    internal static class StartupGate
    {
        private static ILogger? s_log;
        private static IReadOnlyList<string> s_legacy = Array.Empty<string>();
        private static string s_verifierSummary = string.Empty;
        private static bool s_noticeLogged;
        private static IReadOnlyDictionary<TwinCells.Platform.ModuleId, int> s_moduleProxyFailures = new Dictionary<TwinCells.Platform.ModuleId, int>();

        /// <summary>The stamp of build/build.ps1: the version of this build and, without -NoCommitStamp, its commit.</summary>
        internal static string BuildVersion =>
            typeof(StartupGate).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Product.Version;

        /// <summary>True when Twin Cells must stay off (legacy mod present or environment mismatch).</summary>
        public static bool Blocked { get; private set; }

        /// <summary>M1 B3c: module-owned GameProxy members that the verifier found missing, per module (empty when none, or
        /// before Run). ModuleHost.Install passes them to its pre-pass.</summary>
        internal static IReadOnlyDictionary<TwinCells.Platform.ModuleId, int> ModuleProxyFailures => s_moduleProxyFailures;

        /// <summary>Runs the guard and the verifier. Returns true when Twin Cells may install its hooks.</summary>
        public static bool Run(ILogger log)
        {
            s_log = log;
            log.Information(
                "[TwinCells.Startup] {Product:l} {Version:l} protocol={Protocol} build={Build:l}",
                Product.Name,
                BuildVersion,
                Product.Protocol,
                Product.Build);

            // 1. legacy guard
            var guardWatch = Stopwatch.StartNew();
            IReadOnlyList<string> legacy;
            int folderCount = 0, assemblyCount = 0;
            try
            {
                // Twin Cells' own folder is the one DCCM loaded TwinCells.dll from (DefaultModLoader uses
                // Assembly.LoadFrom, so Location is set); it is never counted, whatever it is called.
                var own = typeof(StartupGate).Assembly;
                var ownFolder = string.IsNullOrEmpty(own.Location) ? null : Path.GetDirectoryName(own.Location);
                var folders = ScanModFolders();
                var assemblies = ScanLoadedAssemblies(own);
                folderCount = folders.Count;
                assemblyCount = assemblies.Count;
                legacy = LegacyGuard.Detect(folders, assemblies, ownFolder, own.GetName().Name);
            }
            catch (Exception ex)
            {
                // Fail closed: if coexistence cannot be ruled out, Twin Cells stays off.
                legacy = new[] { "(guard error: " + ex.GetType().Name + ")" };
            }

            guardWatch.Stop();
            s_legacy = legacy;
            if (legacy.Count > 0)
            {
                log.Warning(
                    "[TwinCells.Guard] Legacy mod installed: {Folders:l}. TwinCells installed no hooks.",
                    LegacyGuard.JoinNames(legacy));
            }
            else
            {
                log.Information(
                    "[TwinCells.Guard] ok: no legacy mod (mod folders={FolderCount}, assemblies={AssemblyCount}) in {Ms} ms",
                    folderCount,
                    assemblyCount,
                    guardWatch.ElapsedMilliseconds);
            }

            // 2. environment verifier (also when the guard tripped, so the log always shows both results)
            var verifyWatch = Stopwatch.StartNew();
            var problems = new List<string>();
            string proxyDetail = "not run", hlbootDetail = "not run";
            try
            {
                Verify(problems, out proxyDetail, out hlbootDetail);
            }
            catch (Exception ex)
            {
                problems.Add("verifier error: " + ex.GetType().Name + ": " + ex.Message);
            }

            verifyWatch.Stop();
            if (problems.Count == 0)
            {
                log.Information(
                    "[TwinCells.Verify] ok: {Proxy:l}; {Hlboot:l}; DCCM {Dccm:l} generators={Generators} in {Ms} ms",
                    proxyDetail,
                    hlbootDetail,
                    EnvironmentPins.DccmVersionText,
                    EnvironmentPins.Generators.Count,
                    verifyWatch.ElapsedMilliseconds);
            }
            else
            {
                s_verifierSummary = string.Join("; ", problems);
                log.Warning(
                    "[TwinCells.Verify] FAILED: {Problems:l}. TwinCells installed no hooks. ({Ms} ms)",
                    s_verifierSummary,
                    verifyWatch.ElapsedMilliseconds);
            }

            Blocked = legacy.Count > 0 || problems.Count > 0;
            if (Blocked)
                InstallNotice(log);
            return !Blocked;
        }

        // Every folder under coremod/mods with a modinfo.json, read as data (DCCM skips the others). A folder whose
        // modinfo cannot be read is kept as unreadable: DCCM cannot load it either.
        private static List<ModFolderFacts> ScanModFolders()
        {
            var folders = new List<ModFolderFacts>();
            var root = FolderInfo.Mods.FullPath;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var modinfo = Path.Combine(dir, "modinfo.json");
                if (!File.Exists(modinfo))
                    continue;
                string? json;
                try
                {
                    json = File.ReadAllText(modinfo);
                }
                catch (Exception)
                {
                    json = null;
                }

                folders.Add(ModFolderFacts.Parse(dir, json));
            }

            return folders;
        }

        // Simple name and references of every loaded, non-dynamic assembly except Twin Cells itself. References are
        // read from metadata, so an old fix mod whose DeadCellsMultiplayerMod reference no longer resolves still counts.
        private static List<LoadedAssemblyFacts> ScanLoadedAssemblies(Assembly own)
        {
            var list = new List<LoadedAssemblyFacts>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (ReferenceEquals(assembly, own) || assembly.IsDynamic)
                    continue;
                var name = assembly.GetName().Name;
                if (string.IsNullOrEmpty(name))
                    continue;
                string[] references;
                try
                {
                    references = assembly.GetReferencedAssemblies().Select(r => r.Name ?? string.Empty).ToArray();
                }
                catch (Exception)
                {
                    references = Array.Empty<string>();
                }

                list.Add(new LoadedAssemblyFacts(name, references));
            }

            return list;
        }

        private static void Verify(List<string> problems, out string proxyDetail, out string hlbootDetail)
        {
            // GameProxy members
            var proxy = typeof(dc.en.Hero).Assembly;
            var own = typeof(StartupGate).Assembly;
            using (var stream = own.GetManifestResourceStream(EnvironmentPins.MemberListResource))
            {
                if (stream == null)
                {
                    problems.Add("GameProxy member list resource missing");
                    proxyDetail = "GameProxy list missing";
                }
                else
                {
                    List<string> lines;
                    using (var reader = new StreamReader(stream))
                        lines = ProxyMemberCheck.ReadLines(reader);
                    var check = ProxyMemberCheck.Check(proxy, lines);
                    var modules = ModuleFailures(check, problems);
                    proxyDetail = "GameProxy types=" + check.Types + " methods=" + check.Methods + " fields=" + check.Fields +
                                  " missing=" + check.CoreMissing.Count + (modules.Length > 0 ? " moduleMissing=" + modules : string.Empty);
                    if (!check.CoreOk)
                    {
                        var first = check.CoreMissing.Concat(check.Malformed).Take(3);
                        problems.Add("GameProxy members missing=" + check.CoreMissing.Count + " malformed=" + check.Malformed.Count +
                                     " of " + check.Checked + " (first: " + string.Join(" | ", first) + ")");
                    }
                }
            }

            // hlboot: DCCM's hash of the loaded code, plus the cached file next to GameProxy.dll
            var loaded = ModCore.GameInfo.HlbootHash;
            var loadedHex = loaded != null && loaded.Length > 0 ? Convert.ToHexString(loaded) : null;
            string? fileHex = null;
            var proxyDir = string.IsNullOrEmpty(proxy.Location) ? null : Path.GetDirectoryName(proxy.Location);
            var boot = proxyDir == null ? null : Path.Combine(proxyDir, "hlboot.dat");
            if (boot != null && File.Exists(boot))
                fileHex = Sha256File(boot);
            if (!EnvironmentPins.CheckHlboot(loadedHex, fileHex, out var hlbootProblem))
                problems.Add(hlbootProblem);
            hlbootDetail = "hlboot code sha384=" + EnvironmentPins.Short(loadedHex) + " file sha256=" + EnvironmentPins.Short(fileHex);

            // DCCM 35.13.5
            var modCore = typeof(ModCore.Mods.ModBase).Assembly;
            var hostDir = Path.GetDirectoryName(modCore.Location) ?? string.Empty;
            var hashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pin in EnvironmentPins.Generators)
            {
                var path = Path.Combine(hostDir, pin.Key);
                hashes[pin.Key] = File.Exists(path) ? Sha256File(path) : null;
            }

            problems.AddRange(EnvironmentPins.CheckDccm(modCore.GetName().Version, hashes));
        }

        // Module-owned missing members -> s_moduleProxyFailures (by ModuleId, table order) and the "<Module>:<n>,..." text of
        // the verify line; an owner that names no module is a problem (it blocks, fail closed).
        private static string ModuleFailures(ProxyMemberCheck.Result check, List<string> problems)
        {
            var byModule = new SortedDictionary<TwinCells.Platform.ModuleId, int>();
            foreach (var pair in check.ModuleMissing)
            {
                if (Enum.TryParse<TwinCells.Platform.ModuleId>(pair.Key, false, out var id) && (TwinCells.Platform.ModuleTable.IsDefined(id) || id == TwinCells.Platform.ModuleId.SharedLoot) &&
                    string.Equals(id.ToString(), pair.Key, StringComparison.Ordinal))
                    byModule[id] = pair.Value;
                else
                    problems.Add("GameProxy member owner '" + pair.Key + "' is no module (" + pair.Value + " missing)");
            }

            s_moduleProxyFailures = byModule;
            var text = new List<string>();
            foreach (var pair in byModule)
                text.Add(pair.Key + ":" + pair.Value);
            return string.Join(",", text);
        }

        private static string Sha256File(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        // ------------------------------------------------------------------ notice

        private static void InstallNotice(ILogger log)
        {
            try
            {
                Hook_TitleScreen.mainMenu += NoticeMainMenu;
            }
            catch (Exception ex)
            {
                log.Warning("[TwinCells.Guard] Title notice hook failed: {Message:l}", ex.Message);
            }
        }

        private static void NoticeMainMenu(Hook_TitleScreen.orig_mainMenu orig, TitleScreen self)
        {
            orig(self);
            try
            {
                var russian = GameLanguage.IsRussian();
                string label, help;
                if (s_legacy.Count > 0)
                {
                    label = LegacyGuard.LegacyNoticeLabel(s_legacy, russian);
                    help = LegacyGuard.LegacyNoticeHelp(s_legacy, russian);
                }
                else
                {
                    label = LegacyGuard.VerifierNoticeLabel(russian);
                    help = LegacyGuard.VerifierNoticeHelp(s_verifierSummary, russian);
                }

                int color = 0xFF9090;
                self.addMenu(label.AsHaxeString(), new HlAction(() => { }), help.AsHaxeString(), null, Ref<int>.From(ref color));
                if (!s_noticeLogged)
                {
                    s_noticeLogged = true;
                    s_log?.Information("[TwinCells.Guard] Title notice shown: {Label:l}", label);
                }
            }
            catch (Exception ex)
            {
                if (!s_noticeLogged)
                {
                    s_noticeLogged = true;
                    s_log?.Warning("[TwinCells.Guard] Title notice failed: {Message:l}", ex.Message);
                }
            }
        }
    }
}
