// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Legacy guard (project plan section 6, last row; fact V6): when the base mod, an Alpha2 build or one of the standalone Coop
// fix mods built on the base mod is installed next to Twin Cells, Twin Cells installs no gameplay or network hooks at
// all and shows one title-screen notice naming the folder(s). The old mod keeps running its own hooks; two co-op mods
// in one game would fight over the same game objects. Pure: tests/offline/GuardTests.cs runs it.
//
// Detection follows what DCCM actually loads (review R1-2): a mod is identified by its modinfo.json "name" and the
// assemblies it lists, never by its folder name, so a correct Twin Cells install in a folder that still has an old
// name is not mistaken for the old mod. A mod is legacy when its modinfo name or a listed assembly is a guarded name, or
// when it declares a dependency on the base mod, CoopPack or CoopSyncFixes; a loaded assembly is legacy when its name is
// guarded or it references one of those assemblies (review R2-3). DCCM loads every listed assembly before it constructs
// any mod (DefaultModLoader, OnCollectedModInfo), so the loaded-assembly check also covers mods outside coremod/mods.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using TwinCells.Compat;

namespace TwinCells.Startup
{
    /// <summary>One folder under coremod/mods that holds a modinfo.json, as DCCM would read it.</summary>
    public sealed class ModFolderFacts
    {
        public ModFolderFacts(string path, string? name, IReadOnlyList<string> assemblies, IReadOnlyList<string> dependencies, bool readable)
        {
            Path = path;
            Name = name;
            Assemblies = assemblies;
            Dependencies = dependencies;
            Readable = readable;
        }

        /// <summary>Full folder path.</summary>
        public string Path { get; }

        /// <summary>modinfo "name" (DCCM's identity of the mod); null when the modinfo could not be read.</summary>
        public string? Name { get; }

        /// <summary>modinfo "assemblies", file names without the extension.</summary>
        public IReadOnlyList<string> Assemblies { get; }

        /// <summary>modinfo "dependencies" (modinfo names).</summary>
        public IReadOnlyList<string> Dependencies { get; }

        /// <summary>False when modinfo.json could not be read or parsed (DCCM skips such a folder too).</summary>
        public bool Readable { get; }

        /// <summary>Last path segment, used to name the folder in the notice.</summary>
        public string FolderName => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));

        /// <summary>Parses a modinfo.json text. Never throws: a malformed file gives Readable = false.</summary>
        public static ModFolderFacts Parse(string path, string? json)
        {
            var assemblies = new List<string>();
            var dependencies = new List<string>();
            if (string.IsNullOrWhiteSpace(json))
                return new ModFolderFacts(path, null, assemblies, dependencies, false);
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return new ModFolderFacts(path, null, assemblies, dependencies, false);
                string? name = null;
                foreach (var property in root.EnumerateObject())
                {
                    // DCCM reads modinfo with Newtonsoft (JObject indexer for "name", ToObject for the lists); any
                    // property-name case is accepted here, which can only add a detection, never hide one.
                    if (string.Equals(property.Name, "name", StringComparison.OrdinalIgnoreCase))
                        name = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.ToString();
                    else if (string.Equals(property.Name, "assemblies", StringComparison.OrdinalIgnoreCase))
                        AddStrings(property.Value, assemblies, true);
                    else if (string.Equals(property.Name, "dependencies", StringComparison.OrdinalIgnoreCase))
                        AddStrings(property.Value, dependencies, false);
                }

                return new ModFolderFacts(path, string.IsNullOrWhiteSpace(name) ? null : name!.Trim(), assemblies, dependencies, name != null);
            }
            catch (JsonException)
            {
                return new ModFolderFacts(path, null, assemblies, dependencies, false);
            }
        }

        private static void AddStrings(JsonElement value, List<string> into, bool stripExtension)
        {
            if (value.ValueKind != JsonValueKind.Array)
                return;
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var s = (item.GetString() ?? string.Empty).Trim();
                if (stripExtension)
                    s = System.IO.Path.GetFileNameWithoutExtension(s);
                if (s.Length > 0)
                    into.Add(s);
            }
        }
    }

    /// <summary>One assembly loaded in the process: its simple name and the simple names of its references.</summary>
    public sealed class LoadedAssemblyFacts
    {
        public LoadedAssemblyFacts(string name, IReadOnlyList<string> references)
        {
            Name = name;
            References = references;
        }

        public string Name { get; }

        public IReadOnlyList<string> References { get; }
    }

    public static class LegacyGuard
    {
        /// <summary>
        /// The legacy mods present, each named once: the folder name of every legacy mod folder, then the name of every
        /// legacy loaded assembly that no legacy folder lists (a mod outside coremod/mods). Order: the guarded names in
        /// <see cref="LegacyNames.GuardedMods"/> order, then the others by name. Names compare case-insensitively.
        /// <paramref name="ownFolder"/> (the folder TwinCells.dll was loaded from) and <paramref name="ownAssembly"/> are
        /// never counted.
        /// </summary>
        public static IReadOnlyList<string> Detect(
            IEnumerable<ModFolderFacts?>? modFolders,
            IEnumerable<LoadedAssemblyFacts?>? loadedAssemblies,
            string? ownFolder,
            string? ownAssembly)
        {
            var guarded = new HashSet<string>(LegacyNames.GuardedMods, StringComparer.OrdinalIgnoreCase);
            var markers = new HashSet<string>(LegacyNames.DependencyMarkers, StringComparer.OrdinalIgnoreCase);
            var ownPath = NormalisePath(ownFolder);
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var coveredAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (modFolders != null)
            {
                foreach (var folder in modFolders)
                {
                    if (folder == null || !folder.Readable)
                        continue;
                    if (ownPath != null && string.Equals(NormalisePath(folder.Path), ownPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var legacy = (folder.Name != null && guarded.Contains(folder.Name)) ||
                                 Any(folder.Assemblies, guarded) || Any(folder.Dependencies, markers);
                    if (!legacy)
                        continue;
                    foreach (var a in folder.Assemblies)
                        coveredAssemblies.Add(a);
                    if (seen.Add(folder.FolderName))
                        found.Add(folder.FolderName);
                }
            }

            if (loadedAssemblies != null)
            {
                foreach (var assembly in loadedAssemblies)
                {
                    if (assembly == null || string.IsNullOrWhiteSpace(assembly.Name))
                        continue;
                    var name = assembly.Name.Trim();
                    if (ownAssembly != null && string.Equals(name, ownAssembly, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!guarded.Contains(name) && !Any(assembly.References, markers))
                        continue;
                    if (coveredAssemblies.Contains(name))
                        continue;
                    if (seen.Add(name))
                        found.Add(name);
                }
            }

            found.Sort(CompareNames);
            return found;
        }

        private static int CompareNames(string a, string b)
        {
            int ia = IndexOfGuarded(a), ib = IndexOfGuarded(b);
            if (ia != ib)
                return ia.CompareTo(ib);
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static int IndexOfGuarded(string name)
        {
            for (var i = 0; i < LegacyNames.GuardedMods.Length; i++)
            {
                if (string.Equals(LegacyNames.GuardedMods[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return LegacyNames.GuardedMods.Length;
        }

        private static bool Any(IReadOnlyList<string>? names, HashSet<string> set)
        {
            if (names == null)
                return false;
            foreach (var n in names)
            {
                if (!string.IsNullOrWhiteSpace(n) && set.Contains(n.Trim()))
                    return true;
            }

            return false;
        }

        private static string? NormalisePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                return Path.GetFullPath(path).TrimEnd('\\', '/');
            }
            catch (Exception)
            {
                return path.TrimEnd('\\', '/');
            }
        }

        /// <summary>At most <paramref name="max"/> names, then "(+N)" for the rest (menu label width).</summary>
        public static string ShortNames(IReadOnlyList<string> names, int max)
        {
            if (names.Count <= max)
                return JoinNames(names);
            var first = new List<string>();
            for (var i = 0; i < max; i++)
                first.Add(names[i]);
            return JoinNames(first) + " (+" + (names.Count - max) + ")";
        }

        public static string JoinNames(IReadOnlyList<string> names)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < names.Count; i++)
            {
                if (i > 0)
                    sb.Append(", ");
                sb.Append(names[i]);
            }

            return sb.ToString();
        }

        // Title-screen notice. Inside the game fonts' glyph sets: no em dash, ellipsis, NBSP or typographic quotes.
        // The label names at most three folders; the help text names all of them.
        public static string LegacyNoticeLabel(IReadOnlyList<string> folders, bool russian)
            => russian
                ? "Twin Cells выключена: удалите " + ShortNames(folders, 3)
                : "Twin Cells is off: remove " + ShortNames(folders, 3);

        public static string LegacyNoticeHelp(IReadOnlyList<string> folders, bool russian)
            => russian
                ? "Найдены старые моды: " + JoinNames(folders) + ". Уберите их папки из coremod/mods, иначе Twin Cells не работает."
                : "Old mods found: " + JoinNames(folders) + ". Move their folders out of coremod/mods; until then Twin Cells stays off.";

        public static string VerifierNoticeLabel(bool russian)
            => russian
                ? "Twin Cells выключена: неподдерживаемая версия игры или DCCM"
                : "Twin Cells is off: unsupported game or DCCM version";

        public static string VerifierNoticeHelp(string summary, bool russian)
            => russian
                ? "Нужны Dead Cells и DCCM 35.13.5, для которых собрана Twin Cells. Отличается: " + summary
                : "Twin Cells needs the Dead Cells and DCCM 35.13.5 build it was made for. Different: " + summary;
    }
}
