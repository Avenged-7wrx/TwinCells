// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// ModuleHost's DCCM side (migration design 1.3 "GameInit", D-M1-01; infra.md 3.1.2; batch B3b). Kept in src/Platform/Dccm/,
// not next to ModuleHost.cs: tests/offline/platform and G9's platform suite compile src/Platform/*.cs (one folder, no
// subfolders) with no DCCM reference, and this file needs ModCore, ModCore.Common and Serilog.
//   * ModuleHost.Install(ModBase): ModEntry.Initialize calls it right after StartupGate.Run succeeds (one of the two
//     ModEntry calls of M1). It builds the process inputs (environment, SHA-256 of TwinCells.dll, Product.Build,
//     ModInfo.ModDataRoot, the build data resources (embedded by build.ps1 from B3c), the module-owned GameProxy members
//     StartupGate found missing (B3c), the coremod/logs writer), runs ModuleHost.InstallOnce with the
//     TwinCells logger, and (unless every module is switched off) registers GameInitReceiver with EventSystem.AddReceiver
//     and the process-exit write of the QA files (WireAfterInstall; M1 B3 fixes round 2: G10 wire-after-install runs it
//     with stand-ins for both). B13 warms the GameProxy metadata before the first replica lookup. Never throws into DCCM.
//   * GameInitReceiver: IEventReceiver + IOnGameInit with Priority -1 (GameInitPriority). M1 B3 fixes round 1 (Q14
//     answered offline, VERIFIED on the DCCM 35.13.5 refs): EventReceiverList sorts receivers by Priority ascending (a
//     lower priority runs first; equal priorities in registration order), ModBase's Priority is ModCore.Module's virtual
//     0, ModCore.Modules.Game::Hook_Boot_init1 broadcasts IOnGameInit with ExceptionHandingFlags.Default, so a receiver
//     that throws ends the broadcast and every later receiver is skipped. The int.MaxValue of the design (as OptHost's
//     end-init receiver) would make TwinCells the last receiver, after LocalSaveIsolation (priority 0, loaded before
//     TwinCells on C), whose throw would skip part 16. -1 runs before every priority-0 receiver (LocalSaveIsolation, the
//     QA probe, DCCM's MenuModule) and after DCCM's FsPak (-100), which also ran first on R. It calls ModuleHost.GameInit
//     once, which logs "[TwinCells.Modules] game init: deferred=<n>" so the delivery is visible before part 16 exists
//     (spike S-IF6 in smoke N-a stays the in-game confirmation; G10 scenario gameinit-receiver-order runs the real DCCM
//     EventSystem offline).
//   * SerilogModuleLogSink: one Serilog event per line, the line as one literal property ("{Line:l}"), Warning for
//     failures and Information otherwise.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Mods;
using ModCore.Storage;
using Serilog;
using TwinCells.Identity;

namespace TwinCells.Platform
{
    public static partial class ModuleHost
    {
        private static int s_exitHooked;

        /// <summary>ModEntry.Initialize, right after StartupGate.Run succeeded (D-M1-01): installs the modules in
        /// table order, including CoopGuide. Once per process; never throws.</summary>
        public static void Install(ModBase entry)
        {
            ILogger? logger = null;
            try
            {
                logger = entry?.Logger;
                var sink = new SerilogModuleLogSink(logger);
                ReadBuildData(ReadResource, out var transpilers, out var layout, out var missing);
                var inputs = new HostInputs
                {
                    Environment = Environment.GetEnvironmentVariable,
                    Dll = OwnSha256(),
                    Build = Product.Build,
                    DataRoot = DataRootOf(entry),
                    Transpilers = transpilers,
                    Layout = layout,
                    MissingBuildData = missing,
                    // M1 B3c (migration design 1.7): the module-owned GameProxy members StartupGate.Run found missing
                    MissingProxyMembers = TwinCells.Startup.StartupGate.ModuleProxyFailures,
                    WriteFile = WriteLogFile,
                };
                CompleteInstall(InstallOnce(inputs, sink), r => EventSystem.AddReceiver(r), () => AppDomain.CurrentDomain.ProcessExit += OnProcessExit);
            }
            catch (Exception e)
            {
                try
                {
                    logger?.Warning("{Line:l}", LogPrefix + "host error: " + e.GetType().Name + ": " + FaultGate.Innermost(e));
                }
                catch
                {
                    // never throw into DCCM
                }
            }
        }

        private static bool CompleteInstall(bool installed, Action<GameInitReceiver> register, Action hookExit,
            Assembly? replicaAssembly = null)
        {
            var wired = WireAfterInstall(installed, register, hookExit);
            if (!installed)
                return wired;
            try
            {
                WarmReplicaMetadata(replicaAssembly);
            }
            catch (Exception)
            {
                // The replica resolver handles lookup failures when it runs.
            }
            return wired;
        }

        /// <summary>The wiring after the production install (M1 B3 fixes round 2: split out of Install(ModBase) so that G10
        /// scenario wire-after-install runs it): when this call installed (<paramref name="installed"/>, InstallOnce's
        /// result) and not every module is switched off, one GameInitReceiver goes to <paramref name="register"/> (DCCM's
        /// EventSystem.AddReceiver) and, once per process, <paramref name="hookExit"/> runs (the ProcessExit write of the QA
        /// files). Returns whether the receiver was registered.</summary>
        internal static bool WireAfterInstall(bool installed, Action<GameInitReceiver> register, Action hookExit)
        {
            if (!installed)
                return false;
            var run = s_run;
            if (run == null || run.Switches.AllOff)
                return false;
            register(new GameInitReceiver());
            if (System.Threading.Interlocked.Exchange(ref s_exitHooked, 1) == 0)
                hookExit();
            return true;
        }

        // Keep GameProxy type resolution inside the caller's failure boundary.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WarmReplicaMetadata(Assembly? replicaAssembly) =>
            _ = (replicaAssembly ?? typeof(dc.en.Mob).Assembly).GetTypes();

        private static void OnProcessExit(object? sender, EventArgs e)
        {
            try
            {
                AtExit();
            }
            catch
            {
                // process exit
            }
        }

        private static string OwnSha256()
        {
            try
            {
                var path = typeof(ModuleHost).Assembly.Location;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return "unknown";
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return Convert.ToHexString(SHA256.HashData(stream));
            }
            catch
            {
                return "unknown";
            }
        }

        private static string? DataRootOf(ModBase? entry)
        {
            try
            {
                return entry?.Info?.ModDataRoot?.FullPath;
            }
            catch
            {
                return null;
            }
        }

        private static IReadOnlyList<string>? ReadResource(string name)
        {
            using var stream = typeof(ModuleHost).Assembly.GetManifestResourceStream(name);
            if (stream == null)
                return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var lines = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) != null)
                lines.Add(line);
            return lines;
        }

        private static void WriteLogFile(string name, IReadOnlyList<string> lines)
        {
            var dir = FolderInfo.Logs.FullPath;
            File.WriteAllText(Path.Combine(dir, name), string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        }
    }

    /// <summary>DCCM's IOnGameInit for ModuleHost (registered during Install).</summary>
    internal sealed class GameInitReceiver : IEventReceiver, IOnGameInit
    {
        /// <summary>DCCM runs a lower priority first: -1 is before every ModBase receiver (priority 0) and after DCCM's
        /// FsPak (-100). See the file header (Q14).</summary>
        internal const int GameInitPriority = -1;

        int IEventReceiver.Priority => GameInitPriority;

        public void OnGameInit()
        {
            try
            {
                ModuleHost.GameInit();
            }
            catch
            {
                // never throw into DCCM
            }
        }
    }

    /// <summary>ModuleHost's lines into the TwinCells Serilog logger.</summary>
    internal sealed class SerilogModuleLogSink : IModuleLogSink
    {
        private readonly ILogger? _log;

        public SerilogModuleLogSink(ILogger? log)
        {
            _log = log;
        }

        public void Info(string line) => _log?.Information("{Line:l}", line);

        public void Warn(string line) => _log?.Warning("{Line:l}", line);
    }
}
