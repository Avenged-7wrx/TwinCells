// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading.Tasks;
using HarmonyLib;

namespace TwinCells.Tests.Offline
{
    public static partial class NativeMobIdentityScanTests
    {
        private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const string Owner = "local.deadcells.syncfixes.1";
        private const string IdentitySwitch = "COOP_SYNC_DISABLE_IDENTITY";
        private const string BranchSwitch = "COOP_SYNC_DISABLE_BRANCHES";
        private static readonly Dictionary<object, (bool Dead, object Level)> State =
            new(ReferenceEqualityComparer.Instance);
        private static object? s_repatchOnRead;
        private static Action? s_repatch;
        private static Action? s_afterComparison;
        private static object? s_throwOnRead;
        private static int s_pointerReads;
        private static int s_foreignCalls;
        private static Action<object>? s_afterLevelCheck;

        // Run-MobAliasReplay -RegistryScan isolates the two live predicate calls
        // from tier replacement while Harmony rebuilds the patched comparator.
        public static void ReplayRegistryScan(TestContext context) => Replay(context, null);
        // Run-MobAliasReplay loads the supplied DLL in a fresh process for each side.
        public static void ReplayEnsure(TestContext context, bool optimized) => Replay(context, optimized);

        private static void Replay(TestContext context, bool? optimized)
        {
            var refDir = context.Need("RefDir");
            var build = context.Need("Build");
            Assembly? Resolve(AssemblyLoadContext load, AssemblyName name)
            {
                var file = Path.Combine(refDir, name.Name + ".dll");
                return File.Exists(file) ? load.LoadFromAssemblyPath(file) : null;
            }

            AssemblyLoadContext.Default.Resolving += Resolve;
            try { CheckRegistryScan(context, refDir, build, optimized); }
            finally { AssemblyLoadContext.Default.Resolving -= Resolve; }
        }

        private static void CheckRegistryScan(TestContext context, string refDir, string build, bool? optimized)
        {
            var tc = Assembly.LoadFrom(Path.Combine(build, "mod", "TwinCells", "TwinCells.dll"));
            var proxy = Assembly.LoadFrom(Path.Combine(refDir, "GameProxy.dll"));
            var haxe = Assembly.LoadFrom(Path.Combine(refDir, "HaxeProxy.dll"));
            var hashlink = Assembly.LoadFrom(Path.Combine(refDir, "HashlinkSharp.dll"));
            var mobType = proxy.GetType("dc.en.Mob", true)!;
            var levelType = proxy.GetType("dc.pr.Level", true)!;
            var entity = proxy.GetType("dc.Entity", true)!;
            var haxeBase = haxe.GetType("HaxeProxy.Runtime.HaxeProxyBase", true)!;
            var haxeObject = haxeBase.GetField("<HashlinkObj>k__BackingField", Instance)!;
            var pointer = haxeObject.FieldType.GetField("<HashlinkPointer>k__BackingField", Instance)!;
            var getPointer = haxeBase.GetProperty("HashlinkPointer", Instance)!.GetMethod!;
            var objectType = hashlink.GetType("Hashlink.Proxy.Objects.HashlinkObject", true)!;
            var ms = tc.GetType("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
            var csf = tc.GetType("CoopSyncFixes", true)!;
            var comparator = ms.GetMethod("AreLikelySameNativeMobProxy", Static)!;
            var lookup = ms.GetMethod("TryGetMobSyncId", Static)!;
            var indices = (IDictionary)ms.GetField("trackedMobIndices", Static)!.GetValue(null)!;
            var tracked = (IList)ms.GetField("trackedMobs", Static)!.GetValue(null)!;
            var ids = (IDictionary)ms.GetField("MobToId", Static)!.GetValue(null)!;
            var forward = (IDictionary)ms.GetField("IdToMob", Static)!.GetValue(null)!;
            var aliases = ms.GetField("s_mobSyncAliases", Static)!.GetValue(null)!;
            var removeAlias = aliases.GetType().GetMethod("Remove", new[] { mobType })!;
            var readAlias = aliases.GetType().GetMethod("TryGetValue")!;
            var pending = ms.GetField("s_trackedMobValidationPending", Static)!;
            var currentLevel = ms.GetField("currentLevel", Static)!;
            var levelReady = ms.GetField("s_levelIdentityReady", Static)!;
            var levelToken = ms.GetField("s_levelIdentityToken", Static)!;
            var generation = ms.GetField("s_levelIdentityGeneration", Static)!;
            var hub = tc.GetType("TwinCells.Platform.HookHub", true)!;
            var moduleId = Enum.Parse(tc.GetType("TwinCells.Platform.ModuleId", true)!, "SyncFixes");
            var switches = (IDictionary)csf.GetNestedType("CsfSwitches", BindingFlags.NonPublic)!
                .GetField("Known", Static)!.GetValue(null)!;
            var counters = tc.GetType("TwinCells.Platform.PatchCounters", true)!;
            var host = tc.GetType("TwinCells.Platform.ModuleHost", true)!;
            IReadOnlyList<string>? OpenResource(string name)
            {
                using var stream = tc.GetManifestResourceStream(name);
                if (stream == null)
                    return null;
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Split('\n');
            }

            var data = new object?[] { (Func<string, IReadOnlyList<string>?>)OpenResource, null, null, null };
            host.GetMethod("ReadBuildData", Static)!.Invoke(null, data);
            TestContext.Equal(0, ((IReadOnlyList<string>)data[3]!).Count, "build resources");
            var snapshot = counters.GetMethod("Snapshot", Static)!;
            var reading = tc.GetType("TwinCells.Platform.CounterReading", true)!;
            var key = reading.GetProperty("Key")!;
            var hits = reading.GetProperty("Hits")!;
            (long Identity, long Level) Counts()
            {
                var rows = ((IEnumerable)snapshot.Invoke(null, null)!).Cast<object>().ToArray();
                long Count(string method) => (long)hits.GetValue(rows.Single(row =>
                    ((string)key.GetValue(row)!).EndsWith("/CoopSyncFixes::" + method, StringComparison.Ordinal)))!;
                return (Count("NativeIdentity"), Count("MatchTrackedNativeLevel"));
            }

            object Wrapper(Type type, IntPtr address)
            {
                var wrapper = RuntimeHelpers.GetUninitializedObject(type);
                var obj = RuntimeHelpers.GetUninitializedObject(objectType);
                GC.SuppressFinalize(wrapper);
                GC.SuppressFinalize(obj);
                pointer.SetValue(obj, (IntPtr)address);
                haxeObject.SetValue(wrapper, obj);
                return wrapper;
            }

            var active = Wrapper(levelType, 100);
            var wrongLevel = Wrapper(levelType, 200);
            object Mob(int address, bool dead = false, object? level = null, bool unreadable = false)
            {
                var mob = Wrapper(mobType, address);
                State.Add(mob, (dead, level ?? active));
                if (unreadable)
                    haxeObject.SetValue(mob, null);
                return mob;
            }

            (bool Found, int NetId) Lookup(object probe)
            {
                var args = new[] { probe, (object)(-1) };
                return ((bool)lookup.Invoke(null, args)!, (int)args[1]);
            }

            void Run(string name, object probe, object[] candidates, int[] netIds, int winner, int expectedNetId,
                long expectedEntries, long? expectedLevels = null, bool stale = false, Action? beforeCacheHit = null)
            {
                tracked.Clear();
                ids.Clear();
                forward.Clear();
                indices.Clear();
                removeAlias.Invoke(aliases, new[] { probe });
                pending.SetValue(null, false);
                if (stale)
                    indices[probe] = candidates.Length;
                for (int i = 0; i < candidates.Length; i++)
                {
                    tracked.Add(candidates[i]);
                    if (netIds[i] > 0)
                    {
                        ids[candidates[i]] = netIds[i];
                        forward[netIds[i]] = candidates[i];
                    }
                }

                var before = Counts();
                var result = Lookup(probe);
                var after = Counts();
                TestContext.Equal((winner >= 0, expectedNetId), result, name + " lookup");
                TestContext.Equal(expectedEntries, after.Identity - before.Identity, name + " predicate entries");
                if (expectedLevels.HasValue)
                    TestContext.Equal(expectedLevels.Value, after.Level - before.Level, name + " level checks");
                TestContext.Equal(winner >= 0 ? 1 : 0, indices.Count, name + " index cache writes");
                if (winner >= 0)
                    TestContext.Equal(winner, (int?)indices[candidates[winner]] ?? -1, name + " selected index");
                TestContext.Equal(stale, (bool)pending.GetValue(null)!, name + " stale index invalidation");

                var alias = new object?[] { probe, null };
                TestContext.Equal(winner >= 0, (bool)readAlias.Invoke(aliases, alias)!, name + " alias cache write");
                if (winner >= 0)
                {
                    var entry = alias[1]!;
                    TestContext.Equal(expectedNetId, (int)entry.GetType().GetField("SyncId", Instance)!.GetValue(entry)!,
                        name + " cached NetId");
                    TestContext.Equal(generation.GetValue(null), entry.GetType().GetField("Generation", Instance)!.GetValue(entry),
                        name + " cached generation");
                    beforeCacheHit?.Invoke();
                    TestContext.Equal(result, Lookup(probe), name + " cached alias lookup");
                    TestContext.Equal(after, Counts(), name + " cached lookup bypasses the scan");
                }

                TestContext.True(tracked.Cast<object>().SequenceEqual(candidates, ReferenceEqualityComparer.Instance),
                    name + " tracked list changed");
                TestContext.Equal(netIds.Count(id => id > 0), ids.Count, name + " reverse map count");
                TestContext.Equal(ids.Count, forward.Count, name + " forward map count");
                for (int i = 0; i < candidates.Length; i++)
                    if (netIds[i] > 0)
                    {
                        TestContext.Equal(netIds[i], (int)ids[candidates[i]]!, name + " reverse map");
                        TestContext.True(ReferenceEquals(candidates[i], forward[netIds[i]]), name + " forward map");
                    }

                context.Note($"{name}: index={winner} NetId={result.NetId} aliasCached={winner >= 0} " +
                    $"pending={stale} identity={after.Identity - before.Identity} level={after.Level - before.Level}");
            }

            void Install(bool disabled)
            {
                Environment.SetEnvironmentVariable(IdentitySwitch, disabled ? "1" : null);
                Environment.SetEnvironmentVariable(BranchSwitch, null);
                switches.Remove("IDENTITY");
                switches.Remove("BRANCHES");
                hub.GetMethod("Configure", Static)!.Invoke(null, new[] { data[1], null });
                hub.GetMethod("Begin", Static)!.Invoke(null, new[] { moduleId });
                csf.GetMethod("Initialize", Instance)!.Invoke(Activator.CreateInstance(csf), null);
                var commit = hub.GetMethod("Commit", Static)!.Invoke(null, new[] { moduleId })!;
                TestContext.True((bool)commit.GetType().GetProperty("Ok", Instance)!.GetValue(commit)!,
                    "production CoopSyncFixes transaction committed");
                TestContext.Equal(!disabled, Harmony.GetPatchInfo(comparator)?.Prefixes.Any(p =>
                    p.owner == Owner && p.PatchMethod == csf.GetMethod("NativeIdentity", Static)) == true,
                    "production Initialize registers the CSF comparator according to the identity switch");
            }

            void Rollback() => hub.GetMethod("Rollback", Static)!.Invoke(null, new[] { moduleId });

            var native = new Harmony("TwinCells.Offline.NativeIdentityLeaves");
            var foreign = new Harmony("TwinCells.Offline.NativeIdentityForeign");
            var oldIdentitySwitch = Environment.GetEnvironmentVariable(IdentitySwitch);
            var oldBranchSwitch = Environment.GetEnvironmentVariable(BranchSwitch);
            var oldLevel = currentLevel.GetValue(null);
            var oldReady = levelReady.GetValue(null);
            var oldToken = levelToken.GetValue(null);
            try
            {
                currentLevel.SetValue(null, active);
                levelReady.SetValue(null, true);
                levelToken.SetValue(null, 1);
                counters.GetMethod("Configure", Static)!.Invoke(null, new[] { data[2], (object)false });
                native.Patch(hub.GetMethod("AddEvent", Static)!, prefix: Patch(nameof(SkipNativeEvent)));
                native.Patch(csf.GetMethod("Disabled", Static)!, prefix: Patch(nameof(DisableUnrelatedFeatures)));
                native.Patch(ms.GetMethod("IsSyncMob", Static)!, prefix: Patch(nameof(IsSyncMob)));
                if (optimized.HasValue)
                {
                    var earlierListener = context.Settings.ContainsKey("ThrowingTrace") ?
                        MonoMod.Logs.DebugLog.Subscribe(MonoMod.Logs.LogLevelFilter.Trace, ThrowOnSelectedWrite) : null;
                    void RemoveEarlierListener() { earlierListener?.Dispose(); earlierListener = null; }
                    try
                    {
                        using var preinstalled = context.Settings.ContainsKey("PreinstalledRaw") ?
                            InstallRawPrefix(csf.GetMethod("NativeIdentity", Static)!) : null;
                        Install(disabled: false);
                        CheckEnsure(context, optimized.Value, ms, csf, hashlink, mobType, levelType, active, wrongLevel,
                            Wrapper, Counts, native, foreign, () => { Rollback(); Install(disabled: false); }, RemoveEarlierListener);
                    }
                    finally { RemoveEarlierListener(); }
                    return;
                }
                native.Patch(entity.GetProperty("destroyed", Instance)!.GetMethod!, prefix: Patch(nameof(Destroyed)));
                native.Patch(entity.GetProperty("_level", Instance)!.GetMethod!, prefix: Patch(nameof(Level)));
                native.Patch(ms.GetMethod("GetMobRuntimeClassKeySafe", Static)!, prefix: Patch(nameof(ClassKey)));
                native.Patch(ms.GetMethod("GetWorldX", Static)!, prefix: Patch(nameof(Coordinate)));
                native.Patch(ms.GetMethod("GetWorldY", Static)!, prefix: Patch(nameof(Coordinate)));

                var probe = Mob(1);
                // The legacy comparator can match different pointers by class and position.
                var differentPointer = new[] { Mob(2) };
                var legacyId = new[] { 51 };
                Run("CSF module absent", probe, differentPointer, legacyId, 0, 51, 0, 0);
                Install(disabled: true);
                Run("CSF identity disabled", probe, differentPointer, legacyId, 0, 51, 0, 2);
                Rollback();
                Install(disabled: false);

                Run("alias and stale index", probe, new[] { Mob(2), Mob(1) }, new[] { 1, 31 }, 1, 31, 2, stale: true);
                Run("destroyed and wrong-level wrappers", probe,
                    new[] { Mob(1, dead: true), Mob(1, level: wrongLevel), Mob(2), Mob(1) },
                    new[] { 1, 2, 3, 11 }, 3, 11, 4);
                Run("duplicate pointers prefer lowest mapped NetId", probe,
                    new[] { Mob(1), Mob(1), Mob(1), Mob(2) }, new[] { 0, 72, 41, 3 }, 2, 41, 4);
                Run("unmapped duplicate pointers are ambiguous", probe, new[] { Mob(1), Mob(1), Mob(3) },
                    new[] { 0, 0, 2 }, -1, 0, 3);
                Run("unreadable and zero pointer", probe, new[] { Mob(1, unreadable: true), Mob(0), Mob(2), Mob(1) },
                    new[] { 1, 2, 3, 4 }, 3, 4, 4);
                Run("86 candidate alias miss", probe, Enumerable.Range(2, 85).Select(i => Mob(i)).Append(Mob(1)).ToArray(),
                    Enumerable.Range(1, 86).ToArray(), 85, 86, 86, 172);

                var a = Mob(1);
                var b = Mob(2);
                var netIds = new[] { 72, 41 };
                native.Patch(getPointer, prefix: Patch(nameof(InterceptPointer)));
                // Start the foreign writer during candidate 1, but never wait inside
                // the very detour it is replacing. NativeIdentity catches getter errors,
                // including a worker timeout. Rendezvous after the call returns, before
                // Scan consumes its result or can compare candidate 2.
                var scan = ms.Assembly.GetType(ms.Namespace + ".TrackedMobAliasCache", true)!.GetMethod("Scan", Static)!;
                var observer = new Harmony("TwinCells.Offline.ScanBoundary");
                Task? writer = null;
                s_repatchOnRead = probe;
                s_repatch = () => writer = Task.Factory.StartNew(
                    () => foreign.Patch(comparator, postfix: Patch(nameof(ForeignPostfix))),
                    System.Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                s_afterComparison = () =>
                {
                    s_afterComparison = null;
                    TestContext.True(writer != null, "first comparison triggered the patch worker");
                    writer!.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                    context.Note("worker joined after first comparison");
                };
                s_foreignCalls = 0;
                try
                {
                    observer.Patch(scan, transpiler: Patch(nameof(ObserveComparisons)));
                    Run("foreign postfix installed mid-scan", probe, new[] { a, b }, netIds, 1, 41, 2,
                        stale: true, beforeCacheHit: foreign.UnpatchSelf);
                    TestContext.True(s_afterComparison == null, "observed the live comparison boundary");
                    TestContext.Equal(1, s_foreignCalls, "foreign postfix ran on the next live comparison");
                }
                finally
                {
                    s_afterComparison = null;
                    observer.UnpatchSelf();
                }

                foreign.Patch(csf.GetMethod("NativeIdentity", Static)!, prefix: Patch(nameof(ForeignIdentityPrefix)));
                Run("foreign patch on CSF prefix", probe, new[] { a, b }, netIds, 1, 41, 0,
                    beforeCacheHit: foreign.UnpatchSelf);

                s_throwOnRead = Mob(1);
                s_pointerReads = 0;
                Run("throw-once duplicate pointer", probe, new[] { a, s_throwOnRead }, netIds, 0, 72, 2, stale: true);
                TestContext.Equal(1, s_pointerReads, "throw-once candidate pointer was read once");

                var detachedCandidate = Mob(1);
                var detachedObject = haxeObject.GetValue(detachedCandidate)!;
                var detach = haxeObject.FieldType.GetMethod("Detach", Instance)!;
                var probeLevel = Wrapper(levelType, 100);
                native.Patch(ms.GetMethod("DoesLevelMatchCurrentIdentityLocked", Static)!,
                    postfix: Patch(nameof(AfterLevelCheck)));
                s_afterLevelCheck = level =>
                {
                    // The probe's level is checked second, after the current candidate's level matches.
                    if (!ReferenceEquals(level, probeLevel))
                        return;
                    s_afterLevelCheck = null;
                    detach.Invoke(detachedObject, null);
                };
                Run("candidate detaches during level check", Mob(1, level: probeLevel),
                    new[] { detachedCandidate, Mob(1) }, new[] { 41, 72 }, 1, 72, 2, 4);
                TestContext.Equal(IntPtr.Zero, (IntPtr)pointer.GetValue(detachedObject)!,
                    "NetId 41 wrapper detached during the second level check");

                // The zero candidate must short-circuit before reading the incoming pointer.
                var incoming = Mob(1);
                s_throwOnRead = incoming;
                s_pointerReads = 0;
                Run("incoming pointer throws once after zero candidate", incoming,
                    new[] { Mob(0), Mob(1), Mob(1) }, new[] { 1, 41, 72 }, 2, 72, 3, 6);
                TestContext.Equal(2, s_pointerReads, "incoming pointer read only for the duplicate candidates");

                // The mismatch must still do its level check and consume the one-shot fault before NetId 41.
                var faultLevel = Wrapper(levelType, 100);
                s_throwOnRead = faultLevel;
                s_pointerReads = 0;
                Run("level pointer throws once on first mismatch", probe,
                    new[] { Mob(2, level: faultLevel), Mob(1, level: faultLevel), Mob(1) },
                    new[] { 1, 41, 72 }, 1, 41, 3, 5);
                TestContext.Equal(2, s_pointerReads, "level pointer retried for NetId 41");

                native.Patch(ms.GetMethod("IsClient", Static)!, prefix: Patch(nameof(ThrowRole)));
                Run("throwing role getter after stale index", probe, new[] { a, b }, netIds, 0, 72, 2, stale: true);
            }
            finally
            {
                foreign.UnpatchSelf();
                Rollback();
                hub.GetMethod("ResetForTest", Static)!.Invoke(null, null);
                native.UnpatchSelf();
                counters.GetMethod("Configure", Static)!.Invoke(null, new[] { data[2], (object)true });
                Environment.SetEnvironmentVariable(IdentitySwitch, oldIdentitySwitch);
                Environment.SetEnvironmentVariable(BranchSwitch, oldBranchSwitch);
                switches.Remove("IDENTITY");
                switches.Remove("BRANCHES");
                currentLevel.SetValue(null, oldLevel);
                levelReady.SetValue(null, oldReady);
                levelToken.SetValue(null, oldToken);
                tracked.Clear();
                ids.Clear();
                forward.Clear();
                indices.Clear();
                pending.SetValue(null, false);
                foreach (var mob in State.Keys)
                    removeAlias.Invoke(aliases, new[] { mob });
                State.Clear();
                s_repatchOnRead = null;
                s_repatch = null;
                s_throwOnRead = null;
                s_afterLevelCheck = null;
            }
        }

        private static HarmonyMethod Patch(string name) => new(typeof(NativeMobIdentityScanTests).GetMethod(name, Static)!);
        // The offline process has no HashLink VM. Keep real registration of the managed predicates.
        private static bool SkipNativeEvent() => false;
        private static bool DisableUnrelatedFeatures(string name, ref bool __result)
        {
            __result = true;
            return name == "IDENTITY" || name == "BRANCHES";
        }
        private static bool IsSyncMob(ref bool __result) { __result = true; return false; }
        private static bool Destroyed(object __instance, ref bool __result) { __result = State[__instance].Dead; return false; }
        private static bool Level(object __instance, ref object __result) { __result = State[__instance].Level; return false; }
        private static bool ClassKey(ref string __result) { __result = "Archer"; return false; }
        private static bool Coordinate(ref double __result) { __result = 1200; return false; }
        private static void AfterLevelCheck(object __0) => s_afterLevelCheck?.Invoke(__0);
        private static bool ThrowRole() => throw new InvalidOperationException("injected role failure");
        private static void ForeignPostfix(ref bool __result) { s_foreignCalls++; __result = true; }
        private static bool ForeignIdentityPrefix(ref bool __2, ref bool __result)
        {
            __2 = true; // The comparator result passed by reference to CSF.
            __result = false; // Continue to skip the original legacy comparator.
            return false;
        }

        private static void AfterComparison() => s_afterComparison?.Invoke();

        // Leave the actual predicate and its Boolean result on the original path.
        private static IEnumerable<CodeInstruction> ObserveComparisons(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.opcode == System.Reflection.Emit.OpCodes.Call &&
                    instruction.operand is MethodInfo { Name: "AreLikelySameNativeMobProxy" })
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,
                        typeof(NativeMobIdentityScanTests).GetMethod(nameof(AfterComparison), Static));
            }
        }

        private static void InterceptPointer(object __instance)
        {
            if (ReferenceEquals(__instance, s_repatchOnRead))
            {
                s_repatchOnRead = null;
                s_repatch!();
            }
            if (ReferenceEquals(__instance, s_throwOnRead) && ++s_pointerReads == 1)
                throw new InvalidOperationException("injected first pointer read failure");
        }

        // Give a foreign patch its own worker, independent of the test host's available pool
        // slots. Join it only outside the method it patches: MonoMod waits for every other
        // thread to leave that method, and NativeIdentity turns a timeout there into "false".
        private static Task StartPatch(Action action) => Task.Factory.StartNew(action,
            System.Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        private static void JoinPatch(Task writer) =>
            writer.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        private static void PatchOnWorker(Action action) => JoinPatch(StartPatch(action));
    }
}
