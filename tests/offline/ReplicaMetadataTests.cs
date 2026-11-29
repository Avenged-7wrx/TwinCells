// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using TwinCells.Startup;

namespace TwinCells.Tests.Offline
{
    public static class ReplicaMetadataTests
    {
        private const string ZombieClass = "Zombie";
        private const string MissingClass = "TwinCellsOfflineMissingMobClass";

        public static void TestFirstReplicaLookupAfterWarmup(TestContext ctx)
        {
            using var cold = new ReplicaContext(ctx);
            cold.VerifyPinnedProxyMembers(ctx);
            var original = cold.Resolve(ZombieClass, out double coldMs);
            TestContext.Equal("dc.en.mob.Zombie", original?.FullName, "first cold lookup resolves the concrete mob");
            TestContext.Equal<Type?>(null, cold.Resolve(MissingClass, out _), "cold lookup for missing class");

            using var warm = new ReplicaContext(ctx);
            warm.InstallWithModulesOff();
            TestContext.Equal(0, warm.Cache.Count, "metadata warm-up leaves the replica cache empty");
            var result = warm.Resolve(ZombieClass, out double warmMs);
            TestContext.Equal(original?.FullName, result?.FullName, "first lookup selects the same type in a fresh context");
            TestContext.Equal(warm.Proxy.GetType(original!.FullName!, true), result, "lookup returns the actual GameProxy type");
            TestContext.Equal<Type?>(null, warm.Resolve(MissingClass, out _), "warm lookup for missing class");
            TestContext.True(warm.Cache.Contains(MissingClass) && warm.Cache[MissingClass] == null, "negative lookup is cached");
            TestContext.True(warmMs < 80 && warmMs < coldMs, $"first lookup after startup took {warmMs:F2} ms (cold {coldMs:F2} ms)");
            ctx.Note($"production Install loaded pinned GameProxy, cold={coldMs:F2} ms, warmed first lookup={warmMs:F2} ms");
        }

        public static void TestReplicaMetadataWarmupFailureLeavesStartupAndLookupWorking(TestContext ctx)
        {
            using var session = new ReplicaContext(ctx);
            session.VerifyPinnedProxyMembers(ctx);
            var broken = new FailingAssembly();
            session.WireStartup(broken);
            TestContext.Equal(1, broken.Calls, "first wire attempts the metadata scan once");
            TestContext.Equal(0, session.Cache.Count, "failed warm-up leaves the replica cache empty");
            TestContext.Equal(session.Proxy.GetType("dc.en.mob.Zombie", true), session.Resolve(ZombieClass, out _),
                "normal lookup still finds the concrete type");
            TestContext.Equal<Type?>(null, session.Resolve(MissingClass, out _), "normal lookup still handles a missing class");
        }

        private sealed class FailingAssembly : Assembly
        {
            internal int Calls { get; private set; }

            public override Type[] GetTypes()
            {
                Calls++;
                throw new ReflectionTypeLoadException(Array.Empty<Type>(), Array.Empty<Exception>());
            }
        }

        // Separate collectible contexts give each first lookup the pinned assembly's own runtime metadata state.
        private sealed class ReplicaContext : AssemblyLoadContext, IDisposable
        {
            private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            private readonly string refs;
            private readonly string modDir;
            private readonly Assembly mod;

            internal ReplicaContext(TestContext ctx) : base("twincells-replica-metadata", isCollectible: true)
            {
                refs = ctx.Need("RefDir");
                modDir = Path.Combine(ctx.Need("Build"), "mod", "TwinCells");
                mod = LoadFromAssemblyPath(Path.Combine(modDir, "TwinCells.dll"));
            }

            internal void VerifyPinnedProxyMembers(TestContext ctx)
            {
                using var memberList = File.OpenText(ctx.Need("MemberList"));
                TestContext.True(ProxyMemberCheck.Check(Proxy, ProxyMemberCheck.ReadLines(memberList)).Ok,
                    "the existing startup member verifier passes for pinned GameProxy");
            }

            private Type Mobs => mod.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
            internal Assembly Proxy => LoadFromAssemblyPath(Path.Combine(refs, "GameProxy.dll"));
            internal IDictionary Cache => (IDictionary)Mobs.GetField("s_clientSpawnTypeCache", StaticMembers)!.GetValue(null)!;

            protected override Assembly? Load(AssemblyName name)
            {
                var dependency = Path.Combine(refs, name.Name + ".dll");
                if (!File.Exists(dependency))
                    dependency = Path.Combine(modDir, name.Name + ".dll");
                return File.Exists(dependency) ? LoadFromAssemblyPath(dependency) : null;
            }

            internal Type? Resolve(string name, out double ms)
            {
                var resolve = Mobs.GetMethod("ResolveMobRuntimeType", StaticMembers)!;
                long start = Stopwatch.GetTimestamp();
                var type = (Type?)resolve.Invoke(null, new object[] { name });
                ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                return type;
            }

            internal void InstallWithModulesOff()
            {
                const string disableModules = "TC_MODULES_DISABLE";
                var previous = Environment.GetEnvironmentVariable(disableModules);
                Environment.SetEnvironmentVariable(disableModules, "1");
                try
                {
                    var host = mod.GetType("TwinCells.Platform.ModuleHost", true)!;
                    var install = host.GetMethod("Install", StaticMembers)!;
                    // With all modules off, Install runs without DCCM event registration or module hooks.
                    TestContext.True(!Assemblies.Any(a => a.GetName().Name == "GameProxy"),
                        "GameProxy is unloaded before production Install");
                    install.Invoke(null, new object?[] { null });
                    TestContext.True(Assemblies.Any(a => a.GetName().Name == "GameProxy"),
                        "production Install reaches CompleteInstall and loads GameProxy in the metadata warm-up");
                }
                finally
                {
                    Environment.SetEnvironmentVariable(disableModules, previous);
                }
            }

            internal void WireStartup(Assembly? replicaAssembly = null)
            {
                var host = mod.GetType("TwinCells.Platform.ModuleHost", true)!;
                var moduleTable = mod.GetType("TwinCells.Platform.ModuleTable", true)!;
                var rows = moduleTable.GetProperty("Rows", StaticMembers)!.GetValue(null);
                var moduleId = mod.GetType("TwinCells.Platform.ModuleId", true)!;
                var sink = Activator.CreateInstance(mod.GetType("TwinCells.Platform.ListModuleLogSink", true)!)!;
                // Use the real host's test seam with an empty enabled module list. No part installs or game APIs run.
                host.GetMethod("InstallForTest", StaticMembers)!.Invoke(null,
                    new[] { rows, Array.CreateInstance(moduleId, 0), sink, null });

                var receiver = new List<object>();
                int exitHooks = 0;
                Action<object> register = receiver.Add;
                Action hookExit = () => exitHooks++;
                var wire = host.GetMethod("CompleteInstall", StaticMembers)!;
                TestContext.Equal(true, (bool)wire.Invoke(null, new object?[] { true, register, hookExit, replicaAssembly })!,
                    "startup registers a receiver");
                TestContext.Equal(false, (bool)wire.Invoke(null, new object?[] { false, register, hookExit, replicaAssembly })!,
                    "repeat install skips post-install work");
                TestContext.Equal(1, receiver.Count, "one game-init receiver");
                TestContext.Equal(1, exitHooks, "one process-exit registration");
                receiver[0].GetType().GetMethod("OnGameInit")!.Invoke(receiver[0], null);
                var lines = (List<string>)sink.GetType().GetProperty("Lines")!.GetValue(sink)!;
                TestContext.True(lines.Exists(line => line.EndsWith("game init: deferred=0", StringComparison.Ordinal)),
                    "startup remains able to deliver game init");
            }

            public void Dispose() => Unload();
        }
    }
}
