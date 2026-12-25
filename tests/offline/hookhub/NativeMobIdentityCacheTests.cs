// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MonoMod.Core.Platforms;
using MonoMod.Logs;
using MonoMod.RuntimeDetour;

namespace TwinCells.Tests.Offline
{
    public static partial class NativeMobIdentityScanTests
    {
        private static readonly Dictionary<IntPtr, object> ReplayLevels = new();
        private static Action<IntPtr>? s_onReplayLevel;
        private static Action? s_beforeScan;
        private static int? s_firstIndex;
        private static int s_registrations, s_initialQueues;
        private static object? s_onlyCandidate;
        [ThreadStatic] private static bool t_interruptTrace;
        [ThreadStatic] private static int t_interrupted;

        private static void ThrowOnSelectedWrite(string source, DateTime time, LogLevel level, string message)
        {
            if (t_interruptTrace && source == "MonoMod.Core" && message.StartsWith("Creating simple detour ", StringComparison.Ordinal))
            {
                ++t_interrupted;
                throw new InvalidOperationException("offline listener interrupted Trace");
            }
        }

        private static void CheckColdListener(TestContext context, Action coldLookup)
        {
            var platform = PlatformTriple.Current;
            var test = typeof(NativeMobIdentityScanTests);
            var from = platform.GetNativeMethodBody(test.GetMethod(nameof(UnrelatedTarget), Static)!);
            var to = platform.GetNativeMethodBody(test.GetMethod(nameof(UnrelatedReplacement), Static)!);
            long original = Marshal.ReadInt64(from);
            var mutex = new object();
            using var holding = new ManualResetEventSlim();
            using var walking = new ManualResetEventSlim();
            int validator = Environment.CurrentManagedThreadId;
            bool timedOut = false;
            // Detailed listeners run after the simple Trace multicast. Adding this listener
            // leaves the observer's simple delegate intact, so the real cold walker must run.
            using var listener = DebugLog.Subscribe(LogLevelFilter.Trace, (source, time, level, message, holes) =>
            {
                if (Environment.CurrentManagedThreadId != validator || walking.IsSet || source != "MonoMod.Core" ||
                    !message.StartsWith("Performing method body walk for ", StringComparison.Ordinal) ||
                    !message.Contains("NativeIdentity", StringComparison.Ordinal)) return;
                walking.Set();
                if (Monitor.TryEnter(mutex, TimeSpan.FromSeconds(5))) Monitor.Exit(mutex);
                else timedOut = true; // Release the old implementation's lock cycle so the child can exit normally.
            });
            var writer = Task.Run(() =>
            {
                lock (mutex)
                {
                    holding.Set();
                    TestContext.True(walking.Wait(TimeSpan.FromSeconds(10)), "cold validator reached body walker");
                    using var detour = platform.CreateSimpleDetour(from, to);
                    TestContext.True(Marshal.ReadInt64(from) != original, "concurrent simple detour changed the entry");
                }
            });
            TestContext.True(holding.Wait(TimeSpan.FromSeconds(10)), "writer owns the listener mutex");
            coldLookup();
            writer.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            context.Note($"cold body walker observed={walking.IsSet} mutexTimeout={timedOut} timeoutMs=5000 writerCompleted={writer.IsCompletedSuccessfully}");
            TestContext.True(walking.IsSet && !timedOut, "cold validation must let the patch thread release the listener mutex within 5 seconds");
        }

        private static void CheckColdWorldRetirement(TestContext context, Type ms, object client,
            Action freshContract, Action<string, long> lookup)
        {
            var node = client.GetType();
            node.GetField("_sync", Instance)!.SetValue(client, new object());
            var remotes = node.GetField("_remotes", Instance)!;
            remotes.SetValue(client, Activator.CreateInstance(remotes.FieldType));
            var restart = node.GetMethod("CutPositionWorld", Instance)!.CreateDelegate<Action<bool>>(client);
            var cache = ms.Assembly.GetType(ms.Namespace + ".TrackedMobAliasCache")!;
            var world = cache.GetProperty("CurrentWorld", Static)!;
            var registry = world.PropertyType.GetField("Registry", Instance)!;
            var sync = ms.GetField("Sync", Static)!.GetValue(null)!;
            var gate = cache.GetNestedType("PatchGeneration", BindingFlags.NonPublic)!.GetField("Gate", Static)!.GetValue(null)!;
            int validator = Environment.CurrentManagedThreadId;
            foreach (bool changeChannel in new[] { false, true })
            {
                freshContract();
                var before = world.GetValue(null);
                int walks = 0;
                bool holdsSync = false, holdsGate = false, cutInWalk = false;
                Task? worker = null;
                IDisposable? changedListener = null;
                using var observer = DebugLog.Subscribe(LogLevelFilter.Trace, (source, time, level, message, holes) =>
                {
                    if (Environment.CurrentManagedThreadId != validator || source != "MonoMod.Core" ||
                        !message.StartsWith("Performing method body walk for ", StringComparison.Ordinal) ||
                        !message.Contains("NativeIdentity", StringComparison.Ordinal) || ++walks != 1) return;
                    holdsSync = Monitor.IsEntered(sync);
                    holdsGate = Monitor.IsEntered(gate);
                    worker = Task.Run(() =>
                    {
                        restart(true);
                        if (changeChannel)
                            changedListener = DebugLog.Subscribe(LogLevelFilter.Trace, (_, _, _, _) => { });
                    });
                    cutInWalk = worker.Wait(TimeSpan.FromSeconds(5));
                });
                try
                {
                    lookup("restart during cold validation", 3);
                    worker?.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                    var after = world.GetValue(null);
                    TestContext.True(cutInWalk && holdsSync && !ReferenceEquals(before, after), "restart completed while validation held mob Sync");
                    TestContext.True(registry.GetValue(after) == null, "retired validation left the new alias table empty");
                    if (changeChannel)
                    {
                        lookup("changed listener after restart", 3);
                        TestContext.Equal(1, walks, "unverified channel skipped the body walk");
                        changedListener!.Dispose();
                        changedListener = null;
                    }
                    lookup("first eligible lookup in the new world", 3);
                    TestContext.Equal(2, walks, "the new world must repeat the retired stock body walk");
                    lookup("new world warm lookup", 1);
                    TestContext.Equal(2, walks, "warm lookup retained the new validation");
                    TestContext.True(!holdsGate, "body walk ran outside the notification gate");
                    context.Note($"restart in body walk: changedChannel={changeChannel} heldMobSync={holdsSync} heldGate={holdsGate} workerCompleted={cutInWalk} walks={walks} canonical=1/72");
                }
                finally { changedListener?.Dispose(); }
            }
        }

        private static void BeforeScan() => s_beforeScan?.Invoke();
        private static int AfterScan(int index) { s_firstIndex ??= index; return index; }
        private static void CountRegistration() => ++s_registrations;
        private static void IgnoreEvent(object _) { }
        private static bool CountInitialQueue() { ++s_initialQueues; return false; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnrelatedTarget() { }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnrelatedPostfix() { }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnrelatedReplacement() { }
        private static IEnumerable<CodeInstruction> KeepBody(IEnumerable<CodeInstruction> instructions) => instructions;
        private static void ThrowFromFullScan() => throw new InvalidOperationException("live scan failed");
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AcceptPair(object left, object right)
        {
            ++s_foreignCalls;
            return s_onlyCandidate == null || ReferenceEquals(left, s_onlyCandidate);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AcceptIdentity(object left, object right, ref bool result)
        {
            result = AcceptPair(left, right);
            return false;
        }
        private static IEnumerable<CodeInstruction> ReplaceComparison(MethodBase original)
        {
            bool prefix = original.GetParameters().Length == 3;
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            if (prefix) yield return new CodeInstruction(OpCodes.Ldarg_2);
            yield return new CodeInstruction(OpCodes.Call, typeof(NativeMobIdentityScanTests)
                .GetMethod(prefix ? nameof(AcceptIdentity) : nameof(AcceptPair), Static));
            yield return new CodeInstruction(OpCodes.Ret);
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte NativeComparison(IntPtr left, IntPtr right);
        private static byte NativeStandIn(IntPtr left, IntPtr right) => 0;
        private static SimpleNativeDetour InstallRawPrefix(MethodInfo prefix)
        {
            var replacement = typeof(NativeMobIdentityScanTests).GetMethod(nameof(AcceptIdentity), Static)!;
            var platform = PlatformTriple.Current;
            platform.Compile(prefix);
            platform.Compile(replacement);
            return platform.CreateSimpleDetour(platform.GetNativeMethodBody(prefix), platform.GetNativeMethodBody(replacement));
        }
        private static IEnumerable<DictionaryEntry> Rows(IDictionary map)
        {
            foreach (DictionaryEntry row in map) yield return row;
        }

        // Observe the result Ensure actually consumes. Inject the worker after
        // validation, with the chosen entry and map stamp already on the stack.
        private static IEnumerable<CodeInstruction> ObserveEnsureScans(IEnumerable<CodeInstruction> instructions)
        {
            var test = typeof(NativeMobIdentityScanTests);
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo callee)
                {
                    bool oldScan = callee.Name == "FindTrackedMobIndexLocked" ||
                        (callee.Name == "Scan" && callee.DeclaringType?.Name == "TrackedMobAliasCache");
                    if (oldScan || callee.Name == "TryUseCachedMobLocked")
                        yield return new CodeInstruction(OpCodes.Call, test.GetMethod(nameof(BeforeScan), Static))
                            .MoveLabelsFrom(instruction);
                    yield return instruction;
                    if (oldScan || callee.Name == "FindEnsuredMobIndexLocked")
                        yield return new CodeInstruction(OpCodes.Call, test.GetMethod(nameof(AfterScan), Static));
                }
                else yield return instruction;
            }
        }

        private static object ReadReplayLevel(IntPtr field)
        {
            s_onReplayLevel?.Invoke(field);
            return ReplayLevels[field];
        }

        // Supply the VM's field data below the actual, unpatched Entity and pointer
        // getters. The synthetic addresses are owned by this test and never enter a VM.
        private sealed class ReplayHeap : IDisposable
        {
            private readonly List<IntPtr> _blocks = new();
            private readonly FieldInfo _destroyed, _level;
            private readonly object? _oldDestroyed, _oldLevel, _oldMarshaler;
            private readonly Action<object> _setMarshaler;

            internal ReplayHeap(Type entity, Assembly hashlink)
            {
                _destroyed = entity.GetField("cachedFieldInfo_destroyed", Static)!;
                _level = entity.GetField("cachedFieldInfo__level", Static)!;
                _oldDestroyed = _destroyed.GetValue(null);
                _oldLevel = _level.GetValue(null);
                var singleton = hashlink.GetType("Hashlink.Marshaling.DefaultHashlinkMarshaler", true)!
                    .GetField("<Instance>k__BackingField", Static)!;
                _oldMarshaler = singleton.GetValue(null);
                var setter = new DynamicMethod("SetReplayMarshaler", typeof(void), new[] { typeof(object) }, true);
                var il = setter.GetILGenerator();
                il.Emit(OpCodes.Ldsflda, singleton);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, singleton.FieldType);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ret);
                _setMarshaler = setter.CreateDelegate<Action<object>>();
                var marshaler = MakeMarshaler(singleton.FieldType);
                try
                {
                    SetOffset(_destroyed, 1);
                    SetOffset(_level, 8);
                    _setMarshaler(marshaler);
                }
                catch { Dispose(); throw; }
            }

            private static void SetOffset(FieldInfo field, int offset)
            {
                var cache = Activator.CreateInstance(field.FieldType)!;
                field.FieldType.GetField("hasCache", Instance)!.SetValue(cache, true);
                field.FieldType.GetField("offset", Instance)!.SetValue(cache, (IntPtr)offset);
                field.SetValue(null, cache);
            }

            // The pinned interface includes void* parameters. Emit only the field read
            // the fixture models; any unexpected request fails the comparison.
            private static object MakeMarshaler(Type contract)
            {
                var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("MobReplayHeap"),
                    AssemblyBuilderAccess.RunAndCollect);
                var type = assembly.DefineDynamicModule("heap").DefineType("LevelFieldReader",
                    TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), new[] { contract });
                var callback = type.DefineField("Read", typeof(Func<IntPtr, object>), FieldAttributes.Public | FieldAttributes.Static);
                foreach (var method in contract.GetMethods())
                {
                    var implementation = type.DefineMethod(method.Name, MethodAttributes.Public | MethodAttributes.Virtual,
                        method.ReturnType, method.GetParameters().Select(p => p.ParameterType).ToArray());
                    var il = implementation.GetILGenerator();
                    if (method.Name == "TryReadData")
                    {
                        il.Emit(OpCodes.Ldsfld, callback);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Conv_I);
                        il.Emit(OpCodes.Callvirt, typeof(Func<IntPtr, object>).GetMethod("Invoke")!);
                        il.Emit(OpCodes.Ret);
                    }
                    else
                    {
                        il.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!);
                        il.Emit(OpCodes.Throw);
                    }
                    type.DefineMethodOverride(implementation, method);
                }
                var reader = type.CreateType()!;
                reader.GetField("Read")!.SetValue(null, (Func<IntPtr, object>)ReadReplayLevel);
                return Activator.CreateInstance(reader)!;
            }

            internal IntPtr Allocate(object level)
            {
                var address = Marshal.AllocHGlobal(16);
                _blocks.Add(address);
                Marshal.WriteByte(address, 1, 0);
                ReplayLevels.Add(address + 8, level);
                return address;
            }

            public void Dispose()
            {
                s_onReplayLevel = null;
                _setMarshaler(_oldMarshaler!);
                _destroyed.SetValue(null, _oldDestroyed);
                _level.SetValue(null, _oldLevel);
                foreach (var address in _blocks)
                {
                    ReplayLevels.Remove(address + 8);
                    Marshal.FreeHGlobal(address);
                }
            }
        }

        private static void CheckEnsure(TestContext context, bool optimized, Type ms, Type csf, Assembly hashlink, Type mobType,
            Type levelType, object active, object wrongLevel, Func<Type, IntPtr, object> wrapper,
            Func<(long Identity, long Level)> counts, Harmony native, Harmony foreign, Action reinstall, Action removeEarlierListener)
        {
            var ensure = ms.GetMethod("EnsureMobTracked", Static)!;
            var compare = ms.GetMethod("AreLikelySameNativeMobProxy", Static)!;
            var tracked = (IList)ms.GetField("trackedMobs", Static)!.GetValue(null)!;
            var indices = (IDictionary)ms.GetField("trackedMobIndices", Static)!.GetValue(null)!;
            var ids = (IDictionary)ms.GetField("MobToId", Static)!.GetValue(null)!;
            var forward = (IDictionary)ms.GetField("IdToMob", Static)!.GetValue(null)!;
            var level = ms.GetField("currentLevel", Static)!;
            var generation = ms.GetField("s_levelIdentityGeneration", Static)!;
            var token = ms.GetField("s_levelIdentityToken", Static)!;
            var pending = ms.GetField("s_trackedMobValidationPending", Static)!;
            var aliasTable = ms.GetField("s_mobSyncAliases", Static)!.GetValue(null)!;
            var readAlias = aliasTable.GetType().GetMethod("TryGetValue")!;
            var removeAlias = aliasTable.GetType().GetMethod("Remove", new[] { mobType })!;
            var session = ms.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!;
            var net = session.GetProperty("NetRef", Static)!;
            var oldNet = net.GetValue(null);
            var oldGeneration = generation.GetValue(null);
            var client = RuntimeHelpers.GetUninitializedObject(net.PropertyType);
            GC.SuppressFinalize(client);
            var role = net.PropertyType.GetField("_role", Instance)!;
            role.SetValue(client, Enum.Parse(role.FieldType, "Client"));
            var entity = mobType.Assembly.GetType("dc.Entity", true)!;
            using var heap = new ReplayHeap(entity, hashlink);
            var address = heap.Allocate(active);
            var probe = wrapper(mobType, address);
            var differentAddress = heap.Allocate(active);
            var different = wrapper(mobType, differentAddress);
            var canonical = wrapper(mobType, address);
            var otherAddress = heap.Allocate(active);
            var other = wrapper(mobType, otherAddress);
            var current = new[] { different, canonical, other };
            var map = new[] { 11, 72, 41 };
            var argument = new[] { probe };
            var queue = ms.GetMethod("QueueInitialMobSync", Static)!;
            native.Patch(queue, prefix: Patch(nameof(CountInitialQueue))); // outbound boundary, after registry writes
            native.Patch(ms.GetMethod("AddTrackedMobLocked", Static)!, prefix: Patch(nameof(CountRegistration)));
            net.SetValue(null, client);

            void World(object[] candidates, int[] netIds)
            {
                tracked.Clear(); indices.Clear(); ids.Clear(); forward.Clear();
                removeAlias.Invoke(aliasTable, argument);
                pending.SetValue(null, false);
                for (var i = 0; i < candidates.Length; i++)
                {
                    tracked.Add(candidates[i]);
                    ids[candidates[i]] = netIds[i];
                    forward[netIds[i]] = candidates[i];
                }
            }

            void Check(string name, long expected, object? winner, bool expectPending = false)
            {
                var previous = tracked.Cast<object>().ToArray();
                // Reading these maps through an unknown keyed accessor is conservatively
                // observable by the production cache. Enumerate for out-of-band assertions.
                var previousIds = Rows(ids).ToDictionary(e => e.Key, e => (int)e.Value!, ReferenceEqualityComparer.Instance);
                var before = counts();
                ensure.Invoke(null, argument);
                var after = counts();
                TestContext.Equal(expected, after.Identity - before.Identity,
                    $"{name} entries (level={after.Level-before.Level}, postfix={s_foreignCalls}, winnerIndex={indices[winner ?? probe]})");
                if (winner != null)
                {
                    TestContext.Equal(Array.FindIndex(previous, m => ReferenceEquals(m, winner)),
                        (int?)indices[winner] ?? -1, name + " index");
                    TestContext.Equal(previous.Length, tracked.Count, name + " tracked count");
                    TestContext.Equal(previous.Length, ids.Count, name + " mapped count");
                }
                var afterIds = Rows(ids).ToDictionary(e => e.Key, e => (int)e.Value!, ReferenceEqualityComparer.Instance);
                var afterForward = Rows(forward).ToDictionary(e => (int)e.Key, e => e.Value);
                for (int i = 0; i < previous.Length; i++)
                {
                    TestContext.True(ReferenceEquals(previous[i], tracked[i]), name + " canonical slot " + i);
                    TestContext.Equal(previousIds[previous[i]], afterIds[previous[i]], name + " retained NetId " + i);
                }
                TestContext.Equal(expectPending, (bool)pending.GetValue(null)!, name + " validation flag");
                TestContext.Equal(false, (bool)readAlias.Invoke(aliasTable, new object?[] { probe, null })!,
                    name + " Ensure wrote the NetId alias cache");
                TestContext.Equal(forward.Count, ids.Count, name + " map cardinality");
                foreach (DictionaryEntry row in ids)
                    TestContext.True(ReferenceEquals(row.Key, afterForward[(int)row.Value!]), name + " map inverse");
                context.Note($"{name}={after.Identity-before.Identity}/{after.Level-before.Level}");
            }

            long hit(long full) => optimized ? 1 : full;

            void ReviewChanges()
            {
                var observer = new Harmony("test.twincells.alias-fix4");
                var errors = new List<string>();
                var prefix = csf.GetMethod("NativeIdentity", Static)!;
                var test = typeof(NativeMobIdentityScanTests);
                var replacement = test.GetMethod(nameof(AcceptIdentity), Static)!;
                void Expect(string name, bool ok, string actual)
                {
                    context.Note($"{name}: {actual}");
                    if (!ok) errors.Add($"{name}: {actual}");
                }
                void Warm()
                {
                    World(current, map);
                    ensure.Invoke(null, argument);
                    indices.Clear();
                    s_firstIndex = null;
                    s_registrations = s_initialQueues = s_foreignCalls = 0;
                }
                void Insertion(bool during, bool stale)
                {
                    Warm();
                    var earlier = wrapper(mobType, address);
                    void Insert()
                    {
                        tracked[0] = earlier; ids.Remove(different); ids[earlier] = 11; forward[11] = earlier;
                        tracked.Add(probe); indices[probe] = stale ? 42 : 3; ids[probe] = 99; forward[99] = probe;
                    }
                    int reads = 0;
                    if (during && optimized) s_onReplayLevel = field =>
                    {
                        if (field == address + 8 && ++reads == 2) { s_onReplayLevel = null; Insert(); }
                    };
                    else Insert(); // Freeze-2 control starts its no-cache lookup with the identical registry.
                    var before = counts();
                    try { ensure.Invoke(null, argument); } finally { s_onReplayLevel = null; }
                    long calls = counts().Identity - before.Identity;
                    int? id = s_firstIndex is int i && i >= 0 ? (int?)ids[tracked[i]!] : null;
                    long expected = (during && optimized ? 1 : 0) + (stale ? 4 : 0);
                    bool maps = (int?)ids[earlier] == 11 && ReferenceEquals(earlier, forward[11]) &&
                        (int?)ids[probe] == 99 && ReferenceEquals(probe, forward[99]);
                    Expect($"insertion {(during ? "during lookup" : "before Get")} {(stale ? "stale" : "exact")}",
                        s_firstIndex == (stale ? 0 : 3) && id == (stale ? 11 : 99) && calls == expected && maps &&
                        (int?)indices[earlier] == (stale ? 0 : null) && (int?)indices[probe] == (stale ? null : 3) &&
                        Equals(stale, pending.GetValue(null)) && s_registrations + s_initialQueues == 0,
                        $"first={s_firstIndex}/{id} comparisons={calls} expected={expected} pending={pending.GetValue(null)} maps={maps} registrations={s_registrations} queue={s_initialQueues}");
                }
                void Restored(string name, Action write)
                {
                    Warm();
                    Task.Run(() => { lock (ms.GetField("Sync", Static)!.GetValue(null)!) write(); })
                        .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                    var start = counts();
                    ensure.Invoke(null, argument);
                    var calls = counts().Identity - start.Identity;
                    Expect(name, calls == 3 && s_firstIndex == 1 && (int?)indices[canonical] == 1,
                        $"comparisons={calls} expected=3 first={s_firstIndex}/72");
                }
                void Foreign(string name, Action apply, Action undo)
                {
                    Warm();
                    apply();
                    try
                    {
                        // First the foreign chain produces the stock winner. It must still
                        // be ineligible for certification when its behaviour changes next call.
                        for (int i = 1; i <= 2; ++i)
                        {
                            s_onlyCandidate = i == 1 ? canonical : null;
                            indices.Clear(); s_firstIndex = null; s_foreignCalls = 0;
                            ensure.Invoke(null, argument);
                            int index = i == 1 ? 1 : 0;
                            Expect($"{name} lookup {i}", s_firstIndex == index && s_foreignCalls == 3 && indices.Count == 1 &&
                                (int?)indices[current[index]] == index && s_registrations + s_initialQueues == 0,
                                $"first={s_firstIndex} expected={index}/{map[index]} foreignCalls={s_foreignCalls} expected=3");
                        }
                    }
                    finally { s_onlyCandidate = null; undo(); }
                }
                try
                {
                    observer.Patch(ensure, transpiler: Patch(nameof(ObserveEnsureScans)));
                    if (context.Settings.ContainsKey("GlobalEvents"))
                    {
                        var read = ms.Assembly.GetType(ms.Namespace + ".TrackedMobAliasCache")!
                            .GetNestedType("PatchGeneration", BindingFlags.NonPublic)!.GetProperty("Current", Static)!
                            .GetMethod!.CreateDelegate<Func<long>>();
                        void Change(string name, Action operation)
                        {
                            long before = read();
                            operation();
                            long delta = read() - before;
                            TestContext.True(delta > 0, name + " must advance the global generation");
                            context.Note($"{name}={delta}");
                        }
                        var original = test.GetMethod(nameof(UnrelatedTarget), Static)!;
                        var alternate = test.GetMethod(nameof(UnrelatedPostfix), Static)!;
                        var runtime = PlatformTriple.Current;
                        var first = runtime.GetNativeMethodBody(original);
                        var second = runtime.GetNativeMethodBody(alternate);
                        var third = runtime.GetNativeMethodBody(test.GetMethod(nameof(UnrelatedReplacement), Static)!);
                        var secondAlias = new[] { wrapper(mobType, otherAddress) };
                        World(current, map);
                        void BothAliases(long count)
                        {
                            var start = counts();
                            ensure.Invoke(null, argument);
                            ensure.Invoke(null, secondAlias);
                            TestContext.Equal(count, counts().Identity - start.Identity, "both aliases' comparisons");
                        }
                        BothAliases(6); BothAliases(2);
                        Hook? hook = null;
                        Change("deferred Hook", () => hook = new Hook(original, alternate, false));
                        BothAliases(6); BothAliases(2);
                        using (hook!) { Change("Hook apply", hook!.Apply); Change("Hook undo", hook.Undo); }
                        ILHook? il = null;
                        Change("deferred ILHook", () => il = new ILHook(original, _ => { }, false));
                        using (il!) { Change("ILHook apply", il!.Apply); Change("ILHook undo", il.Undo); }
                        Change("Harmony patch", () => foreign.Patch(original, postfix: Patch(nameof(UnrelatedPostfix))));
                        Change("Harmony unpatch", foreign.UnpatchSelf);
                        Change("Harmony transpiler", () => foreign.CreateProcessor(original).AddTranspiler(Patch(nameof(KeepBody))).Patch());
                        Change("transpiler unpatch", foreign.UnpatchSelf);
                        var standIn = test.GetMethod(nameof(UnrelatedReplacement), Static)!;
                        var reverseHooks = DetourManager.GetDetourInfo(standIn).ILHooks;
                        var oldHooks = reverseHooks.ToArray();
                        Change("Harmony ReversePatch", () => Harmony.ReversePatch(original, new HarmonyMethod(standIn)));
                        Change("reverse undo", reverseHooks.Single(h => !oldHooks.Contains(h)).Undo);
                        NativeHook? nativeHook = null;
                        Change("deferred NativeHook", () => nativeHook = new NativeHook(first, (NativeComparison)NativeStandIn, false));
                        using (nativeHook!) { Change("NativeHook apply", nativeHook!.Apply); Change("NativeHook undo", nativeHook.Undo); }
                        MonoMod.Core.ICoreDetour? managed = null;
                        Change("deferred Core detour", () => managed = MonoMod.Core.DetourFactory.CreateDetour(
                            MonoMod.Core.DetourFactory.Default, original, alternate, false));
                        using (managed!) { Change("Core detour apply", managed!.Apply); Change("Core detour undo", managed.Undo); }
                        MonoMod.Core.ICoreNativeDetour? nativeCore = null;
                        Change("deferred Core native", () => nativeCore = MonoMod.Core.DetourFactory.CreateNativeDetour(
                            MonoMod.Core.DetourFactory.Default, first, second, false));
                        using (nativeCore!) { Change("Core native apply", nativeCore!.Apply); Change("Core native undo", nativeCore.Undo); }
                        SimpleNativeDetour? unrelatedRaw = null;
                        Change("unrelated raw create", () => unrelatedRaw = runtime.CreateSimpleDetour(first, second));
                        using (unrelatedRaw!)
                        {
                            Change("unrelated raw retarget", () => unrelatedRaw!.ChangeTarget(third));
                            Change("unrelated raw undo", unrelatedRaw!.Undo);
                        }
                        return;
                    }
                    if (context.Settings.ContainsKey("ColdListener"))
                    {
                        World(current, map);
                        CheckColdListener(context, () => ensure.Invoke(null, argument));
                        TestContext.Equal(1, s_firstIndex, "cold validation keeps the full scan's winner");
                        return;
                    }
                    if (context.Settings.ContainsKey("ChannelChanges"))
                    {
                        var epochType = ms.Assembly.GetType(ms.Namespace + ".TrackedMobAliasCache")!
                            .GetNestedType("PatchGeneration", BindingFlags.NonPublic)!;
                        var statistics = epochType.GetMethod("Statistics", Static)!.CreateDelegate<Func<(long, bool, long)>>();
                        long Lookup()
                        {
                            var before = counts();
                            s_firstIndex = null;
                            ensure.Invoke(null, argument);
                            TestContext.Equal(1, s_firstIndex, "stock alias winner");
                            return counts().Identity - before.Identity;
                        }
                        foreach (int changes in new[] { 1, 2 })
                        {
                            reinstall(); // Fresh contract, so its first validation really walks the bodies.
                            World(current, map);
                            int walks = 0;
                            var changed = epochType.GetMethod("Changed", Static)!.CreateDelegate<Action<object>>();
                            using (DebugLog.Subscribe(LogLevelFilter.Trace, (source, time, level, message, holes) =>
                            {
                                if (source == "MonoMod.Core" && message.StartsWith("Performing method body walk for ", StringComparison.Ordinal) &&
                                    message.Contains("NativeIdentity", StringComparison.Ordinal) && ++walks <= changes)
                                    changed(epochType);
                            }))
                                TestContext.Equal(3L, Lookup(), "cold lookup with concurrent generations");
                            TestContext.Equal(2, walks, "optimistic validation retries only once");
                            long next = Lookup();
                            TestContext.Equal(changes == 1 ? 1L : 3L, next, "only an unchanged generation publishes");
                            TestContext.Equal(1L, Lookup(), "quiet generation warms");
                            context.Note($"generation changes={changes} validation walks={walks} nextComparisons={next}");
                        }
                        void CheckChannel(string name, Action add, Action remove)
                        {
                            long before = statistics().Item3;
                            add();
                            try
                            {
                                TestContext.True(!statistics().Item2, name + " disqualifies the observer");
                                TestContext.Equal(3L, Lookup(), name + " forces the full lookup");
                                TestContext.Equal(3L, Lookup(), name + " stays on the full lookup");
                                TestContext.Equal(2L, statistics().Item3 - before, name + " counts each rejected lookup once");
                            }
                            finally { remove(); }
                            Lookup(); Lookup(); // A reconstructed multicast can require cold reverification.
                            TestContext.True(statistics().Item2, name + " restored observer");
                            TestContext.Equal(1L, Lookup(), name + " returned to the warm lookup");
                            context.Note($"{name} full=3,3 channelFallbacks=2 restored=1");
                        }
                        IDisposable? extra = null;
                        CheckChannel("Trace", () => extra = DebugLog.Subscribe(LogLevelFilter.Trace, (_, _, _, _) => { }),
                            () => extra!.Dispose());
                        foreach (string name in new[] { "DetourApplied", "DetourUndone", "ILHookApplied", "ILHookUndone",
                            "NativeDetourApplied", "NativeDetourUndone" })
                        {
                            var ev = typeof(DetourManager).GetEvent(name)!;
                            var otherListener = test.GetMethod(nameof(IgnoreEvent), Static)!.CreateDelegate(ev.EventHandlerType!);
                            CheckChannel(name, () => ev.AddEventHandler(null, otherListener), () => ev.RemoveEventHandler(null, otherListener));
                        }
                        long startFallbacks = statistics().Item3;
                        int aliasReads = 0;
                        s_onReplayLevel = field =>
                        {
                            if (field != address + 8 || ++aliasReads != 2) return;
                            s_onReplayLevel = null;
                            extra = DebugLog.Subscribe(LogLevelFilter.Trace, (_, _, _, _) => { });
                        };
                        try
                        {
                            TestContext.Equal(4L, Lookup(), "channel changed during live comparison restarts the full lookup");
                            TestContext.Equal(1L, statistics().Item3 - startFallbacks, "one late channel fallback");
                        }
                        finally { s_onReplayLevel = null; extra?.Dispose(); }
                        context.Note("late channel change comparisons=1+3 channelFallbacks=1");
                        return;
                    }
                    bool throwing = context.Settings.ContainsKey("ThrowingTrace");
                    if (throwing || context.Settings.ContainsKey("SyncProxy"))
                    {
                        var proxyPlatform = PlatformTriple.Current;
                        var info = DetourManager.GetDetourInfo(compare);
                        var state = AccessTools.Field(info.GetType(), "state").GetValue(info)!;
                        var root = AccessTools.Field(state.GetType(), "detourList").GetValue(state)!;
                        var sync = AccessTools.Field(root.GetType(), "SyncInfo").GetValue(root)!;
                        var proxy = (MethodBase)AccessTools.Field(sync.GetType(), "SyncProxy").GetValue(sync)!;
                        var outer = (MonoMod.Core.ICoreDetour)AccessTools.Field(root.GetType(), "syncDetour").GetValue(root)!;
                        TestContext.True(outer.IsApplied && outer.Target == proxy, "active outer detour targets SyncProxy");
                        var proxyEntry = proxyPlatform.GetNativeMethodBody(proxy);
                        var acceptAll = test.GetMethod(nameof(AcceptPair), Static)!;
                        proxyPlatform.Compile(acceptAll);
                        Warm();
                        var start = counts();
                        ensure.Invoke(null, argument);
                        long stockCalls = counts().Identity - start.Identity;
                        if (!throwing) TestContext.Equal(hit(3), stockCalls, "SyncProxy initial warm comparisons");
                        TestContext.Equal(1, s_firstIndex, "SyncProxy initial warm slot");
                        // Keep the outer detour and its destination intact. Only the proxy code changes.
                        var head = Marshal.ReadInt64(proxyPlatform.GetNativeMethodBody(compare));
                        var acceptEntry = proxyPlatform.GetNativeMethodBody(acceptAll);
                        SimpleNativeDetour write;
                        t_interrupted = 0;
                        t_interruptTrace = throwing;
                        try { write = proxyPlatform.CreateSimpleDetour(proxyEntry, acceptEntry); }
                        finally { t_interruptTrace = false; }
                        using (write)
                        {
                            if (throwing)
                            {
                                TestContext.Equal(1, t_interrupted, "earlier Trace listener threw on the SyncProxy write");
                                context.Note($"earlier Trace throws={t_interrupted} stockSlot=1/72 stockComparisons={stockCalls}");
                            }
                            int last = throwing ? 3 : 2;
                            for (int attempt = 0; attempt <= last; ++attempt)
                            {
                                if (throwing && attempt == 2)
                                {
                                    removeEarlierListener();
                                    context.Note("earlier listener removed with the hidden SyncProxy write still active");
                                }
                                if (attempt == last)
                                    foreign.Patch(test.GetMethod(nameof(UnrelatedTarget), Static), postfix: Patch(nameof(UnrelatedPostfix)));
                                s_onlyCandidate = attempt == 1 ? canonical : null;
                                indices.Clear(); s_firstIndex = null; s_foreignCalls = 0;
                                ensure.Invoke(null, argument);
                                int expected = attempt == 1 ? 1 : 0;
                                int index = s_firstIndex ?? -1;
                                int? id = index >= 0 ? (int?)Rows(ids).Single(r => ReferenceEquals(r.Key, tracked[index])).Value : null;
                                Expect("SyncProxy native entry " + attempt, index == expected && id == map[expected] &&
                                    s_foreignCalls == current.Length && (int?)indices[current[expected]] == expected &&
                                    s_registrations + s_initialQueues == 0,
                                    $"first={index}/{id} comparisons={s_foreignCalls} expected={expected}/{map[expected]}");
                            }
                            TestContext.Equal(head, Marshal.ReadInt64(proxyPlatform.GetNativeMethodBody(compare)), "outer jump unchanged");
                        }
                        s_onlyCandidate = null;
                        TestContext.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
                        return;
                    }
                    if (context.Settings.TryGetValue("ReplacementEntry", out var mode))
                    {
                        // Patch with no new prefixes to obtain Harmony's actual callable replacement.
                        var runtime = PlatformTriple.Current;
                        var body = runtime.GetNativeMethodBody(observer.Patch(compare));
                        Warm();
                        var start = counts();
                        ensure.Invoke(null, argument);
                        TestContext.Equal(hit(3), counts().Identity - start.Identity, "initial warm comparisons");
                        TestContext.Equal(1, s_firstIndex, "initial warm slot");
                        if (mode == "Rebuilt")
                        {
                            var rebuilt = runtime.GetNativeMethodBody(observer.Patch(compare));
                            TestContext.True(rebuilt != body, "Harmony created a distinct replacement entry");
                            body = rebuilt;
                        }
                        var outer = runtime.GetNativeMethodBody(compare);
                        long head = Marshal.ReadInt64(outer);
                        // Replay Core's synchronous notification at the real address. Use the
                        // synthetic heap to give all three pairs an equal identity below.
                        DebugLog.Log("MonoMod.Core", LogLevel.Trace, $"Creating simple detour 0x{body:x16} => 0x{0:x16}");
                        if (mode == "Rebuilt") Warm(); // First stock lookup after recreation must not certify.
                        var backing = AccessTools.Field(mobType, "<HashlinkObj>k__BackingField");
                        var same = backing.GetValue(canonical);
                        backing.SetValue(different, same);
                        backing.SetValue(other, same);
                        indices.Clear();
                        s_firstIndex = null;
                        start = counts();
                        ensure.Invoke(null, argument);
                        long comparisons = counts().Identity - start.Identity;
                        int index = s_firstIndex ?? -1;
                        int? id = index >= 0 ? (int?)ids[tracked[index]!] : null;
                        TestContext.Equal(head, Marshal.ReadInt64(outer), "outer jump unchanged");
                        context.Note($"{mode} replacement notification: first={index}/{id} comparisons={comparisons} outerUnchanged=true");
                        TestContext.True(index == 0 && id == 11 && comparisons == 3 && (int?)indices[different] == 0 &&
                            s_registrations + s_initialQueues == 0, "accept-all lookup must select 0/11 after a replacement write");
                        return;
                    }
                    if (context.Settings.ContainsKey("PreinstalledRaw"))
                    {
                        World(current, map);
                        try
                        {
                            s_onlyCandidate = canonical;
                            ensure.Invoke(null, argument);
                            indices.Clear(); s_firstIndex = null; s_foreignCalls = 0;
                            s_onlyCandidate = null;
                            ensure.Invoke(null, argument);
                            TestContext.Equal(0, s_firstIndex, "preinstalled raw prefix must not certify its previous binding");
                            TestContext.Equal(3, s_foreignCalls, "preinstalled raw prefix walks all slots");
                            context.Note("raw prefix already present at CSF configuration first=0/11 foreignCalls=3");
                        }
                        finally { s_onlyCandidate = null; }
                        return;
                    }
                    if (context.Settings.ContainsKey("NativeHookOnly"))
                    {
                        var fn = PlatformTriple.Current.GetNativeMethodBody(compare);
                        Warm();
                        int seen = 0;
                        s_onReplayLevel = field =>
                        {
                            if (field != address + 8 || ++seen != 2) return;
                            s_onReplayLevel = null;
                            using var hook = new NativeHook(fn, (NativeComparison)NativeStandIn);
                            // Only apply and undo here. The managed getter resumes after undo.
                        };
                        var begin = counts();
                        ensure.Invoke(null, argument);
                        long count = counts().Identity - begin.Identity;
                        TestContext.Equal(optimized ? 4L : 3L, count, "NativeHook applied and undone in getter");
                        TestContext.Equal(1, s_firstIndex, "NativeHook retry slot");
                        context.Note($"NativeHook applied and undone in getter comparisons={count} first=1/72");
                        return;
                    }
                    Insertion(false, false); Insertion(false, true); Insertion(true, false); Insertion(true, true);
                    Restored("between calls reverse overwrite/restore", () => { ids[other] = 91; ids[other] = 41; });
                    Restored("between calls forward overwrite/restore", () => { forward[41] = different; forward[41] = other; });
                    Restored("between calls tracked slot overwrite/restore", () => { tracked[0] = other; tracked[0] = different; });
                    foreach (var method in new[] { prefix, compare })
                    {
                        var replace = method == prefix ? replacement : test.GetMethod(nameof(AcceptPair), Static)!;
                        if (method == prefix)
                            Foreign("PatchProcessor transpiler on prefix",
                                () => foreign.Patch(method, transpiler: Patch(nameof(ReplaceComparison))), foreign.UnpatchSelf);
                        else
                        {
                            Warm();
                            foreign.Patch(method, transpiler: Patch(nameof(ReplaceComparison)));
                            try
                            {
                                var start = counts();
                                ensure.Invoke(null, argument);
                                long compared = counts().Identity - start.Identity;
                                // NativeIdentity skips the target's transpiled original.
                                Expect("PatchProcessor transpiler on target", compared == 3 && s_firstIndex == 1 && s_foreignCalls == 0,
                                    $"comparisons={compared} first={s_firstIndex}/72 originalCalls={s_foreignCalls}");
                            }
                            finally { foreign.UnpatchSelf(); }
                        }
                        Hook? hook = null;
                        Foreign("MonoMod Hook on " + method.Name, () => hook = new Hook(method, replace), () => hook!.Dispose());
                        ILHook? ilHook = null;
                        Foreign("MonoMod ILHook on " + method.Name, () => ilHook = new ILHook(method, il =>
                        {
                            var cursor = new MonoMod.Cil.ILCursor(il);
                            cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
                            cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_1);
                            if (method == prefix) cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_2);
                            cursor.Emit(Mono.Cecil.Cil.OpCodes.Call, replace);
                            cursor.Emit(Mono.Cecil.Cil.OpCodes.Ret);
                        }), () => ilHook!.Dispose());
                        ILHookInfo? reverse = null;
                        Foreign("HarmonyX reverse stand-in " + method.Name, () =>
                        {
                            var hooks = DetourManager.GetDetourInfo(method).ILHooks;
                            var old = hooks.ToArray();
                            Harmony.ReversePatch(replace, new HarmonyMethod(method));
                            reverse = hooks.Single(x => !old.Contains(x));
                        }, () => reverse!.Undo());
                    }
                    var platform = PlatformTriple.Current;
                    platform.Compile(replacement);
                    var source = platform.GetNativeMethodBody(prefix);
                    var destination = platform.GetNativeMethodBody(replacement);
                    PlatformTriple.NativeDetour raw = default;
                    void UndoRaw() { raw.Simple.Dispose(); raw.AltHandle?.Dispose(); }
                    // An apply and undo in a single getter leaves both entry bytes and PatchInfo unchanged.
                    Warm();
                    int reads = 0;
                    s_onReplayLevel = field =>
                    {
                        if (field != address + 8 || ++reads != 2) return;
                        s_onReplayLevel = null;
                        raw = platform.CreateNativeDetour(source, destination);
                        UndoRaw();
                    };
                    var before = counts();
                    try { ensure.Invoke(null, argument); } finally { s_onReplayLevel = null; }
                    long calls = counts().Identity - before.Identity;
                    Expect("raw CreateNativeDetour apply/undo in getter", calls == (optimized ? 4 : 3) && s_firstIndex == 1,
                        $"comparisons={calls} expected={(optimized ? 4 : 3)} first={s_firstIndex}/72");
                    Foreign("raw CreateNativeDetour on prefix", () => raw = platform.CreateNativeDetour(source, destination), UndoRaw);
                    var target = platform.GetNativeMethodBody(compare);
                    var accept = test.GetMethod(nameof(AcceptPair), Static)!;
                    platform.Compile(accept);
                    SimpleNativeDetour? simple = null;
                    Foreign("raw CreateSimpleDetour on target",
                        () => simple = platform.CreateSimpleDetour(target, platform.GetNativeMethodBody(accept)), () => simple!.Dispose());
                }
                finally { s_onReplayLevel = null; observer.UnpatchSelf(); }
                TestContext.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
            }

            try
            {
                if (context.Settings.ContainsKey("ColdWorldRetirement"))
                {
                    CheckColdWorldRetirement(context, ms, client, () => { reinstall(); World(current, map); },
                        (name, comparisons) => Check(name, comparisons, canonical));
                    return;
                }
                if (context.Settings.TryGetValue("SteadyOnly", out var seconds))
                {
                    var read = ms.Assembly.GetType(ms.Namespace + ".TrackedMobAliasCache")!
                        .GetNestedType("PatchGeneration", BindingFlags.NonPublic)!.GetProperty("Current", Static)!
                        .GetMethod!.CreateDelegate<Func<long>>();
                    var mobs = Enumerable.Range(0, 86).Select(_ => wrapper(mobType, heap.Allocate(active))).ToArray();
                    var pointer = mobType.GetProperty("HashlinkPointer", Instance)!;
                    var incoming = mobs.Select(m => new[] { wrapper(mobType, (IntPtr)pointer.GetValue(m)!) }).ToArray();
                    World(mobs, Enumerable.Range(1, mobs.Length).ToArray());
                    void Round() { foreach (var item in incoming) ensure.Invoke(null, item); }
                    var duration = TimeSpan.FromSeconds(int.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture));
                    long first;
                    var settle = Stopwatch.StartNew();
                    do { first = read(); Round(); } while (read() != first && settle.ElapsedMilliseconds < 3000);
                    TestContext.Equal(first, read(), "stable epoch for warmup");
                    var begin = counts();
                    long updatesDone = 0;
                    var elapsed = Stopwatch.StartNew();
                    do
                    {
                        Round();
                        updatesDone += incoming.Length;
                    } while (elapsed.Elapsed < duration);
                    long events = read() - first, comparisons = counts().Identity - begin.Identity;
                    var endTime = elapsed.ElapsedMilliseconds;
                    long lastRound, finalGeneration;
                    settle.Restart();
                    do
                    {
                        finalGeneration = read();
                        Round();
                        var last = counts();
                        Round();
                        lastRound = counts().Identity - last.Identity;
                    } while (read() != finalGeneration && settle.ElapsedMilliseconds < 3000);
                    TestContext.Equal(finalGeneration, read(), "stable epoch for final probe");
                    context.Note($"tiered steady play updates={updatesDone} aliases=86 elapsedMs={endTime} notifications={events} identity={comparisons} finalRound={lastRound}");
                    TestContext.Equal((long)incoming.Length, lastRound, "steady aliases remain warm after runtime changes");
                    if (events == 0) TestContext.Equal(updatesDone, comparisons, "one steady comparison per alias");
                    return;
                }
                if (context.Settings.ContainsKey("ReviewOnly") || context.Settings.ContainsKey("NativeHookOnly") ||
                    context.Settings.ContainsKey("PreinstalledRaw") || context.Settings.ContainsKey("SyncProxy") ||
                    context.Settings.ContainsKey("ThrowingTrace") || context.Settings.ContainsKey("ColdListener") ||
                    context.Settings.ContainsKey("ChannelChanges") ||
                    context.Settings.ContainsKey("GlobalEvents") ||
                    context.Settings.ContainsKey("ReplacementEntry"))
                { ReviewChanges(); return; }
                // Enter the scan after Ensure has chosen its lookup, before any slot is
                // compared. On fix 1 this is after Get released the Harmony writer lock.
                var observation = new Harmony("test.twincells.alias-review");
                var failures = new List<string>();
                try
                {
                    observation.Patch(ensure, transpiler: Patch(nameof(ObserveEnsureScans)));
                    var cachedLookup = ms.GetMethod("FindEnsuredMobIndexLocked", Static);
                    if (cachedLookup != null)
                        observation.Patch(cachedLookup, transpiler: Patch(nameof(ObserveEnsureScans)));
                    void ReviewLookup(bool repatch)
                    {
                        World(current, map);
                        ensure.Invoke(null, argument); // establish a warm alias
                        indices.Clear();
                        int reads = 0, faults = 0;
                        var order = new List<char>();
                        s_foreignCalls = s_registrations = s_initialQueues = 0;
                        s_firstIndex = null;
                        if (repatch)
                            s_beforeScan = () =>
                            {
                                s_beforeScan = null;
                                PatchOnWorker(() => foreign.Patch(compare, postfix: Patch(nameof(ForeignPostfix))));
                            };
                        s_onReplayLevel = field =>
                        {
                            order.Add(field == address + 8 ? 'A' : field == differentAddress + 8 ? '0' :
                                field == otherAddress + 8 ? '2' : '?');
                            if (field == address + 8 && ++reads == 2 && !repatch)
                            {
                                ++faults;
                                throw new InvalidOperationException("one-shot second alias level read");
                            }
                        };
                        ensure.Invoke(null, argument);
                        s_onReplayLevel = null;
                        var fields = new object?[] { probe, null };
                        bool ensureCached = (bool)readAlias.Invoke(aliasTable, fields)!;
                        int? firstIndex = s_firstIndex;
                        int index = indices.Count == 1 ? Array.FindIndex(current, m => indices.Contains(m)) : -1;
                        if (index >= 0 && (int?)indices[current[index]] != index) index = -1;
                        int netId = index >= 0 ? (int)ids[current[index]]! : -1;
                        bool maps = tracked.Count == current.Length && ids.Count == current.Length && forward.Count == current.Length &&
                            current.Select((m, i) => ReferenceEquals(m, tracked[i]) && (int?)ids[m] == map[i] &&
                                ReferenceEquals(m, forward[map[i]])).All(ok => ok);
                        int postfixCalls = s_foreignCalls;
                        var args = new object[] { probe, -1 };
                        bool found = (bool)ms.GetMethod("TryGetMobSyncId", Static)!.Invoke(null, args)!;
                        bool cached = (bool)readAlias.Invoke(aliasTable, fields)!;
                        var cacheId = cached ? (int)fields[1]!.GetType().GetField("SyncId", Instance)!.GetValue(fields[1])! : -1;
                        var cacheGen = cached ? fields[1]!.GetType().GetField("Generation", Instance)!.GetValue(fields[1]) : null;
                        string name = repatch ? "repatch before slot zero" : "second alias level read throws";
                        string actual = $"first={firstIndex} repaired={index} NetId={netId} registration={s_registrations} " +
                            $"queue={s_initialQueues} reads={reads}/{string.Concat(order)} postfix={postfixCalls} maps={maps} pending={pending.GetValue(null)} " +
                            $"ensureCache={ensureCached} lookup={found}/{args[1]} cache={cacheId}/{Equals(cacheGen, generation.GetValue(null))}";
                        int wanted = repatch ? 0 : 1;
                        context.Note($"{name}: {actual}");
                        bool liveWalk = string.Concat(order).EndsWith("0AAA2A", StringComparison.Ordinal);
                        if (firstIndex != wanted || index != wanted || netId != map[wanted] || !maps ||
                            (bool)pending.GetValue(null)! || ensureCached || !found || (int)args[1] != netId ||
                            cacheId != netId || !Equals(cacheGen, generation.GetValue(null)) ||
                            s_registrations != 0 || s_initialQueues != 0 || !liveWalk ||
                            faults != (repatch ? 0 : 1) || postfixCalls != (repatch ? 3 : 0))
                            failures.Add($"{name}: expected live winner {wanted}/{map[wanted]} with no registration or queue, got {actual}");
                    }
                    ReviewLookup(false);
                    ReviewLookup(true);
                }
                finally
                {
                    s_onReplayLevel = null;
                    s_beforeScan = null;
                    foreign.UnpatchSelf();
                    observation.UnpatchSelf();
                }
                TestContext.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

                if (optimized)
                {
                    // Keep the warm winner in the LAST slot so no suffix iteration can
                    // accidentally detect the change. Observe every candidate of the retry.
                    var last = new[] { different, other, canonical };
                    void RestartDuringComparison(string name, Action mutate, Action? verify = null)
                    {
                        World(last, map);
                        ensure.Invoke(null, argument);
                        indices.Clear();
                        indices[different] = 0;
                        s_registrations = s_initialQueues = 0;
                        int aliasReads = 0;
                        var retry = new List<IntPtr>();
                        s_onReplayLevel = field =>
                        {
                            if (field == address + 8 && ++aliasReads == 2)
                            {
                                s_onReplayLevel = retry.Add;
                                mutate();
                            }
                        };
                        var before = counts();
                        try { ensure.Invoke(null, argument); }
                        finally { s_onReplayLevel = null; }
                        TestContext.Equal(4L, counts().Identity - before.Identity, name + " retained plus full walk");
                        TestContext.True(retry.Contains(differentAddress + 8) && retry.Contains(otherAddress + 8),
                            name + " full walk visited both preceding slots");
                        TestContext.Equal(2, (int?)indices[canonical] ?? -1, name + " canonical index");
                        TestContext.Equal(0, s_registrations + s_initialQueues, name + " spurious register/queue");
                        verify?.Invoke();
                        var cold = counts();
                        ensure.Invoke(null, argument);
                        TestContext.Equal(3L, counts().Identity - cold.Identity, name + " discarded entry");
                        context.Note(name + "=1+3, next cold=3");
                    }
                    RestartDuringComparison("registry generation during getter",
                        () => generation.SetValue(null, 1 + (int)generation.GetValue(null)!));
                    generation.SetValue(null, oldGeneration);
                    RestartDuringComparison("slot changed and restored", () => { tracked[0] = other; tracked[0] = different; });
                    RestartDuringComparison("reverse map overwritten and restored", () => { ids[other] = 90; ids[other] = 72; });
                    RestartDuringComparison("forward map overwritten and restored", () => { forward[11] = other; forward[11] = different; });
                    RestartDuringComparison("direct index cleared in getter", indices.Clear);
                    RestartDuringComparison("direct index changed in getter", () => indices[probe] = 42,
                        () => TestContext.True(!indices.Contains(probe) && (bool)pending.GetValue(null)!, "retry cleared stale direct index"));
                    RestartDuringComparison("foreign postfix installed and removed", () =>
                    {
                        foreign.Patch(compare, postfix: Patch(nameof(ForeignPostfix)));
                        foreign.UnpatchSelf();
                    });
                    // A real late HookHub install on an unrelated target advances the
                    // generation while the production comparator's patch list stays equal.
                    var hub = ms.Assembly.GetType("TwinCells.Platform.HookHub", true)!;
                    var hubPatch = hub.GetMethod("Patch", Static)!;
                    var module = Enum.Parse(hubPatch.GetParameters()[0].ParameterType, "SyncFixes");
                    var unrelated = typeof(NativeMobIdentityScanTests).GetMethod(nameof(UnrelatedTarget), Static)!;
                    RestartDuringComparison("HookHub generation during getter", () => hubPatch.Invoke(null,
                        new object?[] { module, foreign, unrelated, null, Patch(nameof(UnrelatedPostfix)), null, null }));
                    foreign.UnpatchSelf();

                    // The freeze-2 retry consumes the new exact index ahead of slot zero.
                    World(last, map);
                    ensure.Invoke(null, argument);
                    indices.Clear();
                    var earlier = wrapper(mobType, address);
                    int readsBeforeInsert = 0;
                    s_onReplayLevel = field =>
                    {
                        if (field != address + 8 || ++readsBeforeInsert != 2) return;
                        s_onReplayLevel = null;
                        tracked[0] = earlier; ids.Remove(different); ids[earlier] = 11; forward[11] = earlier;
                        tracked.Add(probe); indices[probe] = 3; ids[probe] = 99; forward[99] = probe;
                    };
                    s_registrations = s_initialQueues = 0;
                    var beforeInsert = counts();
                    try { ensure.Invoke(null, argument); }
                    finally { s_onReplayLevel = null; }
                    TestContext.Equal(1L, counts().Identity - beforeInsert.Identity, "retry returns the exact wrapper before comparing");
                    TestContext.True(!indices.Contains(earlier) && (int?)indices[probe] == 3 && !indices.Contains(canonical),
                        "exact-index retry leaves the other indices alone");
                    TestContext.True((int?)ids[earlier] == 11 && ReferenceEquals(earlier, forward[11]) &&
                        (int?)ids[probe] == 99 && ReferenceEquals(probe, forward[99]), "reentrant registry maps");
                    TestContext.Equal(0, s_registrations + s_initialQueues, "reentry registered or queued");
                    context.Note("valid direct index introduced during lookup=1+0, direct=3/99");

                    // An exception escaping the optional attempt is retried once. An
                    // exception from that fresh scan must reach Ensure's caller intact.
                    var use = ms.GetMethod("TryUseCachedMobLocked", Static)!;
                    var testPatch = new Harmony("test.twincells.alias-fault");
                    try
                    {
                        testPatch.Patch(use, prefix: Patch(nameof(BeforeScan)));
                        World(last, map);
                        ensure.Invoke(null, argument);
                        indices.Clear();
                        s_registrations = s_initialQueues = 0;
                        s_beforeScan = () => throw new InvalidOperationException("cached attempt failed");
                        Check("escaping cache fault starts a live scan", 3, canonical);
                        TestContext.Equal(0, s_registrations + s_initialQueues, "cache fault registered or queued");
                        s_beforeScan = null;
                        Check("escaping cache fault discarded entry", 3, canonical);
                        s_beforeScan = () =>
                        {
                            foreign.Patch(compare, postfix: Patch(nameof(ThrowFromFullScan)));
                            throw new InvalidOperationException("cached attempt failed");
                        };
                        try { ensure.Invoke(null, argument); throw new TestFailure("expected live scan failure"); }
                        catch (TargetInvocationException ex) when (ex.InnerException?.Message == "live scan failed") { }
                        TestContext.Equal(0, s_registrations + s_initialQueues, "live scan fault registered or queued");
                        context.Note("fresh live scan exception escaped");
                    }
                    finally { s_beforeScan = null; testPatch.UnpatchSelf(); foreign.UnpatchSelf(); }
                }

                World(new[] { different, probe, other }, map);
                indices[probe] = 1;
                Check("exact direct index", 0, probe);
                World(current, map);
                Check("cold", 3, canonical);
                indices.Remove(canonical);
                Check("hit repairs canonical index", hit(3), canonical);
                TestContext.True(!indices.Contains(probe), "incoming alias entered the direct index");

                // Ensure's first level read is outside NativeIdentity's catch in both DLLs.
                s_onReplayLevel = _ => throw new InvalidOperationException("first Ensure level read failed");
                var beforeFault = counts();
                try { ensure.Invoke(null, argument); throw new TestFailure("expected the original level exception"); }
                catch (TargetInvocationException ex) when (ex.InnerException?.Message == "first Ensure level read failed") { }
                finally { s_onReplayLevel = null; }
                TestContext.Equal(beforeFault, counts(), "outer level fault entered a predicate");
                TestContext.Equal(1, indices.Count, "outer level fault changed the indices");
                context.Note("outer level fault escaped before comparator");
                foreign.Patch(ms.GetMethod("DoesLevelMatchCurrentIdentityLocked", Static)!,
                    postfix: Patch(nameof(AfterLevelCheck)));
                Check("warm foreign level postfix", 3, canonical);
                foreign.UnpatchSelf();
                Check("rewarm after level patch", 3, canonical);

                generation.SetValue(null, (int)oldGeneration! + 1);
                Check("generation changed", 3, canonical);
                Check("generation warm", hit(3), canonical);
                ms.GetMethod("RemoveTrackedMobLocked", Static)!.Invoke(null, new[] { probe, "replay_alias" });
                Check("unregistered alias", 3, canonical, true);
                pending.SetValue(null, false);
                token.SetValue(null, 7);
                Check("identity token changed", 3, canonical);
                level.SetValue(null, wrapper(levelType, (IntPtr)100));
                Check("level wrapper changed", 3, canonical);

                var replacement = wrapper(mobType, address);
                tracked[1] = replacement;
                ids.Remove(canonical); ids[replacement] = 72; forward[72] = replacement;
                Check("canonical slot replaced", 3, replacement);
                tracked[0] = wrapper(mobType, address); // Same count; old winning slot still exact.
                ids.Remove(different); ids[tracked[0]!] = 11; forward[11] = tracked[0];
                Check("duplicate replaces other slot", 3, tracked[0]);
                Check("duplicate stays on full scan", 3, tracked[0]);
                tracked.RemoveAt(0); ids.Remove(forward[11]!); forward.Remove(11);
                Check("removal moves winner", 2, replacement);
                Check("removal warm", hit(2), replacement);

                ids[replacement] = 99; forward.Remove(72); forward[99] = replacement;
                Check("NetId rebound", 2, replacement);
                indices[probe] = 42;
                Check("stale direct index", 2, replacement, true);
                pending.SetValue(null, false);
                foreign.Patch(net.PropertyType.GetProperty("IsHost")!.GetMethod!, prefix: Patch(nameof(ThrowRole)));
                indices[probe] = -1;
                Check("stale index with throwing role", 2, replacement, true);
                foreign.UnpatchSelf();
                pending.SetValue(null, false);
                Check("rewarm after role patch", 2, replacement);
                foreign.Patch(compare, postfix: Patch(nameof(ForeignPostfix)));
                Check("warm foreign comparator", 2, other);
                foreign.UnpatchSelf();
                Check("after foreign patch", 2, replacement);
                reinstall();
                Check("original prefix reinstalled", 2, replacement);
                // Change the shared native fields after the first duplicate has passed its
                // level checks, then restore them. List version, slots and IDs stay fixed.
                var duplicate = wrapper(mobType, address);
                World(new[] { different, canonical, duplicate }, new[] { 11, 72, 41 });
                int fieldReads = 0;
                s_onReplayLevel = field =>
                {
                    if (field == address + 8 && ++fieldReads == 4) Marshal.WriteByte(address, 1, 1);
                };
                Check("dead duplicate", 3, canonical);
                Marshal.WriteByte(address, 1, 0);
                fieldReads = 0;
                s_onReplayLevel = field =>
                {
                    if (field == address + 8 && ++fieldReads == 5) ReplayLevels[field] = wrongLevel;
                };
                Check("wrong-level duplicate", 3, canonical);
                s_onReplayLevel = null;
                ReplayLevels[address + 8] = active;
                Check("duplicate becomes eligible", 3, duplicate);

                // MonoMod lets no writer change the comparator while this thread is inside it, and HarmonyX
                // removes the old wrapper before it installs the new one. Start the worker inside the
                // comparison and join it where the comparison has returned, before its result is used.
                // Otherwise the next slots can run on the unpatched body between those two steps.
                var boundary = new Harmony("test.twincells.alias-worker");
                Task? writer = null;
                try
                {
                    boundary.Patch(ms.GetMethod(optimized ? "TryUseCachedMobLocked" : "FindTrackedMobIndexLocked", Static)!,
                        transpiler: Patch(nameof(ObserveComparisons)));
                    World(current, map);
                    Check("before worker repatch", 3, canonical);
                    // Ensure checks the incoming level first. Repatch on the canonical's left level
                    // read. A speculative lookup restarts at zero under the new postfix.
                    // Freeze-2 is already in its live walk and continues to the last slot.
                    int reads = 0;
                    s_foreignCalls = 0;
                    s_onReplayLevel = field =>
                    {
                        if (field != address + 8 || ++reads != (optimized ? 2 : 3)) return;
                        s_onReplayLevel = null;
                        s_afterComparison = () => { s_afterComparison = null; JoinPatch(writer!); };
                        writer = StartPatch(() => foreign.Patch(compare, postfix: Patch(nameof(ForeignPostfix))));
                    };
                    long levels = counts().Level;
                    Check("worker repatches in retained comparison", optimized ? 4 : 3, optimized ? different : other);
                    TestContext.True(writer?.IsCompletedSuccessfully == true && s_afterComparison == null,
                        "worker joined after the comparison it overlaps");
                    // The retained comparison itself succeeds. Only the new patch may reject it.
                    TestContext.Equal(optimized ? 9L : 7L, counts().Level - levels, "worker row reads both levels of every pair");
                    TestContext.Equal(optimized ? 3 : 1, s_foreignCalls, "worker postfix on live scan slots");
                }
                finally { s_onReplayLevel = null; s_afterComparison = null; boundary.UnpatchSelf(); }
                foreign.UnpatchSelf();

                Check("before CSF repatch", 3, canonical);
                foreign.Patch(csf.GetMethod("NativeIdentity", Static)!, prefix: Patch(nameof(ForeignIdentityPrefix)));
                Check("warm foreign CSF prefix", 0, different);
                foreign.UnpatchSelf();

                World(current, map);
                Check("before death", 3, canonical);
                Marshal.WriteByte(address, 1, 1);
                Check("dead alias and owner", (optimized ? 1 : 0) + 3 + 6, null);
                TestContext.Equal(4, tracked.Count, "legacy add after dead match declined");
                TestContext.True(ReferenceEquals(probe, tracked[3]), "dead fallback appended the incoming wrapper");
                TestContext.Equal(3, (int)indices[probe]!, "dead fallback index");
                TestContext.Equal(0, (int)ids[probe]!, "dead fallback retained legacy NetId zero");
                context.Note($"dead result tracked={tracked.Count} aliasIndex={indices[probe]} NetId={ids[probe]}");
                Marshal.WriteByte(address, 1, 0);
                World(current, map);
                Check("before wrong level", 3, canonical);
                ReplayLevels[address + 8] = wrongLevel;
                Check("wrong level alias", 0, canonical);
                ReplayLevels[address + 8] = active;
                ms.GetMethod("ResetMobTrackingStateLocked", Static)!.Invoke(null, null);
                aliasTable = ms.GetField("s_mobSyncAliases", Static)!.GetValue(null)!;
                level.SetValue(null, active);
                ms.GetField("s_levelIdentityReady", Static)!.SetValue(null, true);
                token.SetValue(null, 7);
                World(current, map);
                Check("registry reset at same generation", 3, canonical);
                indices.Remove(canonical);
                role.SetValue(client, Enum.Parse(role.FieldType, "Host"));
                Check("host takes original scan", 3, canonical);
                role.SetValue(client, Enum.Parse(role.FieldType, "Client"));

                if (optimized)
                {
                    // Same token, NetIds, wrappers and tracked-list version throughout. Only the
                    // production transport boundary can make the next lookup pay for a full scan.
                    var node = net.PropertyType;
                    node.GetField("_sync", Instance)!.SetValue(client, new object());
                    foreach (var f in node.GetFields(Instance))
                    {
                        if (f.Name == "_remotes") f.SetValue(client, Activator.CreateInstance(f.FieldType));
                        if (f.FieldType.Name.StartsWith("PendingQueue") || f.FieldType.Name.StartsWith("LatestValueQueue"))
                            f.SetValue(client, f.FieldType.GetConstructor(Instance, null, new[] { typeof(int) }, null)!.Invoke(new object[] { 128 }));
                    }
                    void ClearWire() => node.GetMethod("ClearMobSyncQueues", Instance)!.Invoke(client, null);
                    World(current, map);
                    Check("before integrated draw", 3, canonical);
                    var drawType = ms.GetNestedType("ClientMobDraw", BindingFlags.NonPublic)!;
                    var targetType = ms.GetNestedType("ClientMobState", BindingFlags.NonPublic)!;
                    var targets = (IDictionary)ms.GetField("clientMobTargets", Static)!.GetValue(null)!;
                    targets[canonical] = Activator.CreateInstance(targetType, 0d, 0d, 1, 10, 10, "", "", 1d, 0d, 0d, 0d, false, false);
                    // NET-mob smooth 1 dropped Accept's animation and snap arguments (generation, NetId, host frame, life remain).
                    drawType.GetMethod("Accept", Static)!.Invoke(null, new object[] { canonical, 7, 72, 1d, 10 });
                    var draw = drawType.GetMethod("Find", Static)!.Invoke(null, new[] { canonical });
                    TestContext.True(draw != null && (bool)drawType.GetMethod("StillBound", Instance)!.Invoke(draw, null)!,
                        "draw binding names the canonical owner of NetId 72");
                    Check("draw ownership read retains warm alias", 1, canonical);
                    drawType.GetMethod("Reset", Static)!.Invoke(null, null);
                    targets.Remove(canonical);
                    node.GetMethod("CutPositionHistory", Instance)!.Invoke(client, null);
                    Check("pose-only cut retains warm alias", 1, canonical);
                    node.GetMethod("CutPositionWorld", Instance)!.Invoke(client, new object[] { true });
                    Check("restart world cut rescans", 3, canonical);
                    node.GetMethod("ClearOrderedWorldReceiveLocked", Instance)!.Invoke(client, null);
                    Check("ordered receive cleanup rescans", 3, canonical);
                    ClearWire();
                    Check("wire epoch reset rescans", 3, canonical);
                    Check("rewarmed wire epoch", 1, canonical);

                    void CutDuringComparison()
                    {
                        int aliasReads = 0;
                        s_onReplayLevel = field =>
                        {
                            if (field == address + 8 && ++aliasReads == 2)
                            {
                                s_onReplayLevel = null;
                                ClearWire();
                            }
                        };
                    }
                    try
                    {
                        CutDuringComparison();
                        Check("wire cut during warm comparison retries", 1 + 3, canonical);
                        CutDuringComparison();
                        Check("wire cut during cold scan", 3, canonical);
                        Check("retired scan cannot warm next wire epoch", 3, canonical);
                        Check("new wire epoch certified", 1, canonical);
                    }
                    finally { s_onReplayLevel = null; }
                }

                const int updates = 4096;
                var cache = ms.Assembly.GetType(ms.Namespace + ".TrackedMobAliasCache");
                var epoch = cache?.GetNestedType("PatchGeneration", BindingFlags.NonPublic)!
                    .GetProperty("Current", Static)!.GetMethod!.CreateDelegate<Func<long>>();
                var storm = Enumerable.Range(0, 86).Select(i =>
                    i == 43 ? canonical : wrapper(mobType, heap.Allocate(active))).ToArray();
                World(storm, Enumerable.Range(1, 86).ToArray());
                var start = counts();
                long eventStart = epoch?.Invoke() ?? 0;
                var timer = Stopwatch.StartNew();
                for (int i = 0; i < updates; ++i) ensure.Invoke(null, argument);
                timer.Stop();
                long singleEvents = (epoch?.Invoke() ?? 0) - eventStart;
                var end = counts();
                long identities = optimized ? storm.Length + updates - 1 : (long)storm.Length * updates;
                TestContext.Equal(identities, end.Identity - start.Identity, "storm predicate entries");
                TestContext.Equal(2 * identities + updates, end.Level - start.Level, "storm level entries");
                TestContext.Equal(43, (int)indices[canonical]!, "storm canonical index");
                TestContext.Equal(1, indices.Count, "only canonical index written");
                TestContext.Equal(86, ids.Count, "storm reverse map");
                TestContext.Equal(86, forward.Count, "storm forward map");
                var lookupArgs = new[] { probe, (object)(-1) };
                var lookup = ms.GetMethod("TryGetMobSyncId", Static)!;
                TestContext.True((bool)lookup.Invoke(null, lookupArgs)!, "storm NetId resolved");
                TestContext.Equal(44, (int)lookupArgs[1], "storm returned NetId");
                var cached = new object?[] { probe, null };
                TestContext.True((bool)readAlias.Invoke(aliasTable, cached)!, "storm NetId cached by lookup");
                TestContext.Equal(44, (int)cached[1]!.GetType().GetField("SyncId", Instance)!.GetValue(cached[1])!,
                    "storm cached NetId");
                context.Note(FormattableString.Invariant($"updates={updates} candidates=86 identity={end.Identity-start.Identity} level={end.Level-start.Level} elapsedMs={timer.Elapsed.TotalMilliseconds:F2} index=43 NetId=44"));

                // One distinct incoming wrapper per native mob, interleaved as in preUpdate.
                // Each first observation pays for a full scan. All 86 owners must survive.
                World(storm, Enumerable.Range(1, storm.Length).ToArray());
                var getAddress = mobType.GetProperty("HashlinkPointer", Instance)!;
                var aliases = storm.Select(m => new[] { wrapper(mobType, (IntPtr)getAddress.GetValue(m)!) }).ToArray();
                const int rounds = 400;
                start = counts();
                eventStart = epoch?.Invoke() ?? 0;
                timer.Restart();
                for (int round = 0; round < rounds; round++)
                    foreach (var alias in aliases) ensure.Invoke(null, alias);
                timer.Stop();
                long populationEvents = (epoch?.Invoke() ?? 0) - eventStart;
                end = counts();
                int calls = rounds * aliases.Length;
                long populationEntries = optimized ? storm.Length * storm.Length + calls - aliases.Length : (long)calls * storm.Length;
                TestContext.Equal(populationEntries, end.Identity - start.Identity, "population predicate entries");
                TestContext.Equal(2 * populationEntries + calls, end.Level - start.Level, "population level entries");
                TestContext.Equal(storm.Length, indices.Count, "only the population's canonical slots repaired");
                for (int i = 0; i < aliases.Length; i++)
                {
                    TestContext.Equal(i, (int)indices[storm[i]]!, "population index");
                    TestContext.Equal(i + 1, (int)ids[storm[i]]!, "population reverse map");
                    TestContext.True(ReferenceEquals(storm[i], forward[i + 1]), "population forward map");
                    var fields = new object?[] { aliases[i][0], null };
                    TestContext.True(!(bool)readAlias.Invoke(aliasTable, fields)!, "population Ensure wrote a NetId alias");
                    var args = new object[] { aliases[i][0], -1 };
                    TestContext.True((bool)lookup.Invoke(null, args)! && (int)args[1] == i + 1, "population NetId");
                    TestContext.True((bool)readAlias.Invoke(aliasTable, fields)!, "population lookup cached its winner");
                    TestContext.Equal(i + 1, (int)fields[1]!.GetType().GetField("SyncId", Instance)!.GetValue(fields[1])!,
                        "population cached NetId");
                }
                context.Note(FormattableString.Invariant($"population updates={calls} aliases={aliases.Length} identity={end.Identity-start.Identity} level={end.Level-start.Level} elapsedMs={timer.Elapsed.TotalMilliseconds:F2} checkedNetIds={aliases.Length}"));
                if (optimized)
                {
                    TestContext.Equal(0L, singleEvents, "single-alias steady mutation count");
                    TestContext.Equal(0L, populationEvents, "interleaved steady mutation count");
                    context.Note($"steady mutation notifications: single={singleEvents}/{updates} interleaved={populationEvents}/{calls}");
                    // Measure the production Get and final CheckPatches/repair with typed arguments.
                    // Build the delegate and rewarm after the out-of-band map assertions first.
                    ensure.Invoke(null, aliases[0]);
                    var get = cache!.GetMethod("Get", Static)!;
                    var args = new object[] { cache.GetProperty("CurrentWorld", Static)!.GetValue(null)!,
                        aliases[0][0], tracked, indices, ids, forward, active,
                        generation.GetValue(null)!, token.GetValue(null)! };
                    var entry = Expression.Variable(get.ReturnType);
                    var scanOnly = Expression.Variable(typeof(bool));
                    var check = get.ReturnType.GetMethod("CheckPatches", Instance)!;
                    var lookupHit = Expression.Lambda<Func<bool>>(Expression.Block(new[] { entry, scanOnly },
                        Expression.Assign(entry, Expression.Call(get, get.GetParameters().Select((p, i) =>
                            p.IsOut ? (Expression)scanOnly : Expression.Constant(args[i], p.ParameterType)))),
                        Expression.AndAlso(Expression.NotEqual(entry, Expression.Constant(null, get.ReturnType)),
                            Expression.Call(entry, check, scanOnly, Expression.Constant(indices, check.GetParameters()[1].ParameterType))))).Compile();
                    TestContext.True(lookupHit(), "warm cache lookup before allocation sample");
                    bool stable = true;
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 10000; ++i) stable &= lookupHit();
                    allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    TestContext.True(stable, "all measured cache lookups hit and repaired the slot");
                    TestContext.Equal(0L, allocated, "warm cache lookup allocated bytes");
                    context.Note($"warm cache lookups=10000 allocatedBytes={allocated}");
                    var callEnsure = Expression.Lambda<Action>(Expression.Call(ensure,
                        Expression.Constant(aliases[0][0], mobType))).Compile();
                    callEnsure();
                    allocated = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 10000; ++i) callEnsure();
                    allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    TestContext.Equal(0L, allocated, "complete warm Ensure allocated bytes");
                    context.Note($"complete warm Ensure calls=10000 allocatedBytes={allocated}");
                    using (DebugLog.Subscribe(LogLevelFilter.Trace, (_, _, _, _) => { }))
                    {
                        callEnsure();
                        var statistics = cache.GetNestedType("PatchGeneration", BindingFlags.NonPublic)!.GetMethod("Statistics", Static)!
                            .CreateDelegate<Func<(long, bool, long)>>();
                        long rejected = statistics().Item3;
                        long comparisons = counts().Identity;
                        allocated = GC.GetAllocatedBytesForCurrentThread();
                        for (int i = 0; i < 10000; ++i) callEnsure();
                        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                        TestContext.Equal(0L, allocated, "unverified-channel Ensure allocated bytes");
                        TestContext.Equal(10000L, statistics().Item3 - rejected, "one channel fallback per full Ensure");
                        TestContext.Equal(10000L * storm.Length, counts().Identity - comparisons, "all candidates checked on every fallback");
                        context.Note($"complete channel fallbacks=10000 comparisons={counts().Identity - comparisons} allocatedBytes={allocated}");
                    }
                }
                ReviewChanges();
                if (optimized)
                {
                    var observe = cache!.GetNestedType("PatchGeneration", BindingFlags.NonPublic)!.GetMethod("Observe", Static)!
                        .CreateDelegate<Action<string, DateTime, LogLevel, string>>();
                    var changed = cache.GetNestedType("PatchGeneration", BindingFlags.NonPublic)!.GetMethod("Changed", Static)!
                        .CreateDelegate<Action<object>>();
                    const string unrelatedWrite = "Creating simple detour 0x0000000000000001 => 0x0000000000000002";
                    observe("MonoMod.Core", default, LogLevel.Trace, unrelatedWrite);
                    changed(cache);
                    long before = epoch!();
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 10000; ++i)
                    {
                        observe("MonoMod.Core", default, LogLevel.Trace, unrelatedWrite);
                        observe("MonoMod.Core", default, LogLevel.Trace, "Retargeting simple detour 0x1");
                        observe("MonoMod.Core", default, LogLevel.Trace, "Undoing simple detour 0x1");
                        observe("MonoMod.RuntimeDetour", default, LogLevel.Trace, "Creating Hook from test");
                        observe("MonoMod.RuntimeDetour", default, LogLevel.Trace, "Creating ILHook for test");
                        changed(cache);
                    }
                    allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    TestContext.Equal(60000L, epoch() - before, "each notification advanced the epoch");
                    TestContext.Equal(0L, allocated, "notification allocated bytes");
                    context.Note($"observer notifications=60000 generationDelta={epoch() - before} allocatedBytes={allocated}");
                }
            }
            finally
            {
                removeAlias.Invoke(aliasTable, argument);
                net.SetValue(null, oldNet);
                generation.SetValue(null, oldGeneration);
                s_onReplayLevel = null;
            }
        }
    }
}
