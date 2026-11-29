// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// EnvironmentPins.FileMatches (migration design 1.7, decision D-M1-08; batch M1 B3c): does a DCCM framework file the parts pin
// (HashlinkSharp.dll, 0Harmony.dll, ModCore.Common.dll; the constants and the decision are in EnvironmentPins.cs) equal its
// pin? Each Alpha2 part keeps its own check site and its own fail-closed reaction (a sub-feature, a sub-part or the part);
// only the hash moves here. In its own file because it consults ModuleHost.FileMatchesOverride (src/Platform), and
// tests/offline and gate G8 compile EnvironmentPins.cs without src/Platform.
//   1. ModuleHost.FileMatchesOverride, set only while a ModuleHost.InstallForTest run gives one (TestOverrides.FileMatches:
//      the G10 scenario file-pin-mismatch), answers first and is never memoised.
//   2. Otherwise the loaded file: the non-dynamic assembly of this process whose simple name is the file name without
//      ".dll" and whose Location is a file of exactly that name; when several are loaded, the one in TwinCells' own load
//      context (the copy TwinCells binds to, as the Alpha2 parts read typeof(Harmony).Assembly.Location). Its SHA-256 is
//      computed once per file name and memoised for the process (the files do not change while the game runs).
//   3. No such assembly, no Location or an unreadable file: false (fail closed, as an Alpha2 part whose pin check threw).
// A file name without a pin throws ArgumentException (a porting mistake, never a mismatch). Never logs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace TwinCells.Startup
{
    public static partial class EnvironmentPins
    {
        private static readonly object s_filesGate = new object();
        private static readonly Dictionary<string, bool> s_fileMatches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when the loaded DCCM framework file <paramref name="fileName"/> (HashlinkSharp.dll, 0Harmony.dll,
        /// ModCore.Common.dll) has its pinned SHA-256 (D-M1-08). ModuleHost's test override answers first.</summary>
        public static bool FileMatches(string fileName)
        {
            if (fileName == null)
                throw new ArgumentNullException(nameof(fileName));
            if (PinOf(fileName) == null)
                throw new ArgumentException("no pin for the file '" + fileName + "' (EnvironmentPins.PinnedFiles)", nameof(fileName));
            var over = TwinCells.Platform.ModuleHost.FileMatchesOverride;
            if (over != null)
                return over(fileName);
            lock (s_filesGate)
            {
                if (s_fileMatches.TryGetValue(fileName, out var known))
                    return known;
                bool result;
                try
                {
                    result = HashMatches(fileName, LoadedFileSha256(fileName));
                }
                catch (Exception)
                {
                    result = false;
                }

                s_fileMatches[fileName] = result;
                return result;
            }
        }

        // SHA-256 (hex) of the loaded assembly file named fileName, or null when no such file is loaded
        private static string? LoadedFileSha256(string fileName)
        {
            string simple = fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? fileName.Substring(0, fileName.Length - 4) : fileName;
            var own = AssemblyLoadContext.GetLoadContext(typeof(EnvironmentPins).Assembly);
            Assembly? pick = null;
            int found = 0;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic || !string.Equals(a.GetName().Name, simple, StringComparison.OrdinalIgnoreCase))
                    continue;
                string location = a.Location;
                if (string.IsNullOrEmpty(location) || !string.Equals(Path.GetFileName(location), fileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                found++;
                if (pick == null || ReferenceEquals(AssemblyLoadContext.GetLoadContext(a), own))
                    pick = a;
            }

            if (pick == null || found == 0)
                return null;
            using var stream = new FileStream(pick.Location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }
}
