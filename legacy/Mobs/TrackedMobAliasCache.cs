// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using dc.en;
using dc.pr;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using MonoMod.Core;
using MonoMod.Core.Platforms;
using MonoMod.Logs;
using MonoMod.RuntimeDetour;
using TwinCells.Startup;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // Only EnsureMobTracked asks for a shortcut. All registry operations below run under Sync.
    internal static class TrackedMobAliasCache
    {
        private static PatchContract? s_contract;
        // A transport thread may retire a world while game code holds MobsSynchronization.Sync.
        // Each lookup holds its original world, so even a scan finishing after a cut can only
        // publish into its retired table. The transport never takes the mob registry lock.
        internal sealed class World { internal Registry? Registry; }
        private static World s_world = new();
        internal static World CurrentWorld => Volatile.Read(ref s_world);

        internal static void Configure(MethodInfo? identity, MethodInfo? level, string owner)
        {
            PatchContract? contract = null;
            try
            {
                if (identity != null && level != null &&
                    EnvironmentPins.FileMatches("0Harmony.dll") && EnvironmentPins.FileMatches("HashlinkSharp.dll") &&
                    PatchGeneration.Ready)
                    contract = new PatchContract(identity, level, owner);
            }
            catch (Exception) { } // The optional cache can always decline to the production scan.
            Volatile.Write(ref s_contract, contract);
            TwinCells.Platform.ModuleHost.ReadAliasObserver = contract == null ? null : PatchGeneration.Statistics;
        }

        internal static void Reset() => Volatile.Write(ref s_world, new World());
        internal static void Forget(Mob mob) => CurrentWorld.Registry?.Aliases.Remove(mob);

        internal static Entry? Get(World world, Mob mob, List<Mob> tracked, Dictionary<Mob, int> indices,
            Dictionary<Mob, int> reverse, Dictionary<int, Mob> forward, Level? level, int generation, int token,
            out bool scanOnly)
        {
            scanOnly = Volatile.Read(ref s_contract) == null || !PatchGeneration.AllowLookup();
            if (scanOnly) return null;
            var registry = world.Registry;
            if (registry == null || mob == null || !registry.Aliases.TryGetValue(mob, out var entry))
                return null;

            // A direct entry, including a stale one, belongs to FindTrackedMobIndexLocked.
            if (entry.MatchesRegistry(mob, tracked, indices, reverse, forward, level, generation, token) &&
                entry.CheckPatches(out scanOnly))
                return entry;
            registry.Aliases.Remove(mob);
            return null;
        }

        // Dictionary's version misses overwrites and removes. Preserve the exact dictionary
        // field types used by the ports. Count unknown keyed access conservatively, including
        // reads. Only the cache's own non-reentrant dictionary probes use the known-read path.
        internal sealed class MapKeys : IEqualityComparer<Mob>, IEqualityComparer<int>
        {
            internal static readonly MapKeys Indices = new();
            internal static readonly MapKeys NetIds = new();
            private static long s_netAccess;
            [ThreadStatic] private static bool s_reading;
            [ThreadStatic] internal static long IndexAccess;
            internal static long NetStamp => Volatile.Read(ref s_netAccess);
            internal static bool Read<K, V>(Dictionary<K, V> map, K key, out V value) where K : notnull
            {
                s_reading = true;
                try { return map.TryGetValue(key, out value!); }
                finally { s_reading = false; }
            }
            private void Access()
            {
                if (this == Indices) ++IndexAccess;
                else if (!s_reading) Interlocked.Increment(ref s_netAccess);
            }
            public bool Equals(Mob? a, Mob? b) => ReferenceEquals(a, b);
            public bool Equals(int a, int b) => a == b;
            public int GetHashCode(Mob key)
            {
                Access();
                return RuntimeHelpers.GetHashCode(key);
            }
            public int GetHashCode(int key)
            {
                Access();
                return key;
            }
        }

        // One epoch for the pinned HarmonyX / MonoMod process. The raw Core notification
        // precedes its write. A completed manager-owned write can certify a new epoch,
        // but cannot cancel another writer's notification, even on the same thread.
        private static class PatchGeneration
        {
            internal static readonly object Gate = new();
            private static long s_value, s_unclaimed, s_channelFallbacks;
            [ThreadStatic] private static long t_creates, t_undos;
            private static readonly Type Factory = typeof(PlatformTriple).Assembly.GetType(
                "MonoMod.Core.Platforms.PlatformTripleDetourFactory", true)!;
            private static readonly Type ManagedDetour = Factory.GetNestedType("Detour", BindingFlags.NonPublic)!;
            private static readonly List<ICoreDetour> Hooks = new();
            private static readonly List<Channel> Channels = new(7);
            private static readonly IDisposable? Subscription;
            internal static readonly bool Ready;
            internal static long Current => Volatile.Read(ref s_value);
            internal static bool CanCertify => Volatile.Read(ref s_unclaimed) == 0;
            internal static (long, bool, long) Statistics()
            {
                lock (Gate) return (s_value, CanCertify && ChannelsMatch(), Volatile.Read(ref s_channelFallbacks));
            }

            static PatchGeneration()
            {
                if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
                    typeof(DetourManager).Module.ModuleVersionId != new Guid("ea55f61d-1f17-4c63-917f-99f024605ad2") ||
                    typeof(PlatformTriple).Module.ModuleVersionId != new Guid("f8c125cd-9cfc-4f7a-a164-0897c3f6bc02") ||
                    typeof(DebugLog).Module.ModuleVersionId != new Guid("d8713a93-e588-4cdd-bb22-b6fc6460839b"))
                    return;
                try
                {
                    var readTrace = MakeTraceReader();
                    DebugLog.OnLogMessage trace = Observe;
                    Subscription = DebugLog.Subscribe(LogLevelFilter.Trace, trace);
                    Channels.Add(new Channel(readTrace, trace, readTrace()));
                    SubscribeFirst<ILHookInfo>(nameof(DetourManager.ILHookApplied));
                    SubscribeFirst<ILHookInfo>(nameof(DetourManager.ILHookUndone));
                    SubscribeFirst<DetourInfo>(nameof(DetourManager.DetourApplied));
                    SubscribeFirst<DetourInfo>(nameof(DetourManager.DetourUndone));
                    SubscribeFirst<MonoMod.RuntimeDetour.NativeDetourInfo>(nameof(DetourManager.NativeDetourApplied));
                    SubscribeFirst<MonoMod.RuntimeDetour.NativeDetourInfo>(nameof(DetourManager.NativeDetourUndone));
                    var node = typeof(DetourManager).GetNestedType("ManagedChainNode", BindingFlags.NonPublic)!;
                    var root = typeof(DetourManager).GetNestedType("RootManagedChainNode", BindingFlags.NonPublic)!;
                    foreach (var method in new[] { AccessTools.DeclaredMethod(node, "UndoTrampolineDetour"),
                        AccessTools.DeclaredMethod(node, "UpdateDetour"), AccessTools.DeclaredMethod(node, "StealTrampoline"),
                        AccessTools.DeclaredMethod(root, "UpdateDetour") })
                        Instrument(method, il => InstrumentManager(il, method.DeclaringType == root ? 2 : 1));
                    var box = ManagedDetour.GetNestedType("ManagedDetourBox", BindingFlags.NonPublic)!;
                    Instrument(AccessTools.DeclaredMethod(box, "OnMethodCompiled"), ObserveManagedRecompile);
                    // NativeHook and the two default Core factory methods also support
                    // constructing without applying. Their pinned constructors have no creation trace.
                    foreach (var method in new MethodBase[] { AccessTools.DeclaredConstructor(typeof(NativeHook),
                        new[] { typeof(IntPtr), typeof(Delegate), typeof(IDetourFactory), typeof(DetourConfig), typeof(bool) }),
                        AccessTools.DeclaredMethod(Factory, "CreateDetour"), AccessTools.DeclaredMethod(Factory, "CreateNativeDetour") })
                        Instrument(method, CountConstruction);
                    var context = AssemblyLoadContext.GetLoadContext(typeof(PatchGeneration).Assembly);
                    if (context?.IsCollectible == true) context.Unloading += Detach;
                    Ready = true;
                }
                catch (Exception) { Detach(null); } // Unsupported emitter: use the original lookup.
            }

            // A multicast is immutable. A changed reference always costs a full lookup.
            // Only a list with continuous first-listener coverage can be certified again.
            private sealed class Channel
            {
                private readonly Func<Delegate?> _read;
                private readonly Delegate _first;
                private readonly Delegate? _original;
                private Delegate? _verified;

                internal Channel(Func<Delegate?> read, Delegate first, Delegate? installed)
                {
                    _read = read;
                    _first = first;
                    if (installed != null && ReferenceEquals(installed.GetInvocationList()[0], first))
                        _verified = _original = installed;
                }

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                internal bool Matches()
                {
                    var verified = Volatile.Read(ref _verified);
                    return verified != null && ReferenceEquals(_read(), verified);
                }

                internal void Recheck()
                {
                    if (_original == null) return; // A prior Trace listener could already have hidden a raw write.
                    var live = _read();
                    // Removing an appended listener can recreate the original multicast as a new object.
                    if (ReferenceEquals(live, _first) || _original.Equals(live))
                        Volatile.Write(ref _verified, live);
                }
            }

            private static Func<Delegate?> MakeTraceReader()
            {
                // PostMessage reads the current subscriptions snapshot, then SimpleRegs[Trace].
                // The detailed listeners run afterwards. Loading the original snapshot once would
                // miss a concurrent SubscribeCore/Dispose, which publishes a copy by compare-exchange.
                var subscriptions = AccessTools.DeclaredField(typeof(DebugLog), "subscriptions");
                var method = new DynamicMethod("ReadSimpleTraceListener", typeof(Delegate), Type.EmptyTypes,
                    typeof(PatchGeneration), true);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, AccessTools.DeclaredField(typeof(DebugLog), "Instance"));
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Ldfld, subscriptions);
                il.Emit(OpCodes.Ldfld, AccessTools.DeclaredField(subscriptions.FieldType, "SimpleRegs"));
                il.Emit(OpCodes.Ldc_I4, (int)LogLevel.Trace);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Ret);
                return method.CreateDelegate<Func<Delegate?>>();
            }

            private static void SubscribeFirst<T>(string name) where T : class
            {
                // The pinned manager uses field-like events. Harmony can already have an ILHook
                // listener. Prepend ours atomically and preserve every existing listener's order.
                var field = AccessTools.StaticFieldRefAccess<Action<T>>(AccessTools.DeclaredField(typeof(DetourManager), name));
                ref var slot = ref field();
                Action<T> listener = Changed;
                Action<T>? previous;
                Action<T> installed;
                do
                {
                    previous = Volatile.Read(ref slot);
                    installed = listener + previous;
                } while (!ReferenceEquals(Interlocked.CompareExchange(ref slot, installed, previous), previous));
                Channels.Add(new Channel(() => Volatile.Read(ref field()), listener, installed));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool ChannelsMatch()
            {
                foreach (var channel in Channels)
                    if (!channel.Matches()) return false;
                return true;
            }

            internal static bool AllowLookup()
            {
                if (ChannelsMatch()) return true;
                ChannelFallback();
                return false;
            }

            internal static void ChannelFallback()
            {
                Interlocked.Increment(ref s_channelFallbacks);
                foreach (var channel in Channels) channel.Recheck();
            }

            private static void Detach(AssemblyLoadContext? _)
            {
                Subscription?.Dispose();
                DetourManager.ILHookApplied -= Changed;
                DetourManager.ILHookUndone -= Changed;
                DetourManager.DetourApplied -= Changed;
                DetourManager.DetourUndone -= Changed;
                DetourManager.NativeDetourApplied -= Changed;
                DetourManager.NativeDetourUndone -= Changed;
                for (int i = Hooks.Count - 1; i >= 0; --i) Hooks[i].Dispose();
                Hooks.Clear();
            }

            private static void Changed(object _) => Advance();
            private static void Advance() { lock (Gate) ++s_value; }

            private static void Instrument(MethodBase method, MonoMod.Cil.ILContext.Manipulator edit)
            {
                // These methods include the manager's own updater. A RuntimeDetour ILHook
                // here would reenter the chain it was still constructing. Refuse an
                // occupied entry and use Core's managed detour on the pinned original IL.
                if (DetourManager.GetDetourInfo(method).IsDetoured || !MethodSite.HasOriginalEntry(method))
                    throw new NotSupportedException("MonoMod writer is already redirected");
                using var copy = new MonoMod.Utils.DynamicMethodDefinition(method);
                using var il = new MonoMod.Cil.ILContext(copy.Definition);
                il.Invoke(edit);
                var target = copy.Generate();
                long before = t_creates;
                Hooks.Add(DetourFactory.Default.CreateDetour(method, target));
                AcknowledgeCreate(before);
            }

            private static void CountConstruction(MonoMod.Cil.ILContext il) =>
                new MonoMod.Cil.ILCursor(il).Emit(Mono.Cecil.Cil.OpCodes.Call,
                    AccessTools.DeclaredMethod(typeof(PatchGeneration), nameof(Advance)));

            private static void Observe(string source, DateTime time, LogLevel level, string message)
            {
                if (source == "MonoMod.RuntimeDetour")
                {
                    if (message.StartsWith("Creating Hook from ", StringComparison.Ordinal) ||
                        message.StartsWith("Creating ILHook for ", StringComparison.Ordinal))
                        Advance();
                    return;
                }
                if (source != "MonoMod.Core") return;
                if (message.StartsWith("Creating simple detour ", StringComparison.Ordinal)) ++t_creates;
                else if (message.StartsWith("Undoing simple detour ", StringComparison.Ordinal)) ++t_undos;
                else if (!message.StartsWith("Retargeting simple detour ", StringComparison.Ordinal)) return;
                lock (Gate) { ++s_unclaimed; ++s_value; }
            }

            // Only the pinned manager's call sites below can acknowledge one successful
            // stock write. A raw write, a custom factory, a failed operation or a nested
            // extra write leaves the count outstanding. The epoch itself never decreases.
            private static ICoreDetour CreateManaged(IDetourFactory factory, MethodBase source, MethodBase target, bool apply)
            {
                long before = t_creates;
                var detour = factory.CreateDetour(source, target, apply);
                if (apply && factory.GetType() == Factory && detour.GetType() == ManagedDetour) AcknowledgeCreate(before);
                return detour;
            }

            private static void ApplyManaged(ICoreDetourBase detour)
            {
                long before = t_creates;
                detour.Apply();
                if (detour.GetType() == ManagedDetour) AcknowledgeCreate(before);
            }

            private static void AcknowledgeCreate(long before)
            {
                if (t_creates != before) lock (Gate) --s_unclaimed;
            }

            private static void UndoManaged(ICoreDetourBase detour)
            {
                long before = t_undos;
                detour.Undo();
                if (detour.GetType() == ManagedDetour && t_undos != before)
                    lock (Gate) --s_unclaimed;
            }

            // The pinned managed factory re-applies its own hook when CoreCLR tiers
            // a method. Credit exactly the one physical create that successfully returned.
            private static SimpleNativeDetour Recompile(PlatformTriple platform, IntPtr from, IntPtr to, int size, IntPtr writable)
            {
                long before = t_creates;
                var result = platform.CreateSimpleDetour(from, to, size, writable);
                AcknowledgeCreate(before);
                return result;
            }

            private static void ObserveManagedRecompile(MonoMod.Cil.ILContext il)
            {
                var cursor = new MonoMod.Cil.ILCursor(il);
                if (!cursor.TryGotoNext(i => i.Operand is Mono.Cecil.MethodReference m &&
                    m.DeclaringType.FullName == typeof(PlatformTriple).FullName && m.Name == nameof(PlatformTriple.CreateSimpleDetour)))
                    throw new NotSupportedException("Unrecognized managed recompilation");
                cursor.Next!.OpCode = Mono.Cecil.Cil.OpCodes.Call;
                cursor.Next.Operand = il.Import(AccessTools.DeclaredMethod(typeof(PatchGeneration), nameof(Recompile)));
            }

            private static void InstrumentManager(MonoMod.Cil.ILContext il, int expected)
            {
                int matched = 0;
                foreach (var instruction in il.Body.Instructions)
                {
                    if (instruction.Operand is not Mono.Cecil.MethodReference method) continue;
                    string? replacement = (method.DeclaringType.FullName, method.Name) switch
                    {
                        ("MonoMod.Core.DetourFactory", "CreateDetour") => nameof(CreateManaged),
                        ("MonoMod.Core.ICoreDetourBase", "Apply") => nameof(ApplyManaged),
                        ("MonoMod.Core.ICoreDetourBase", "Undo") => nameof(UndoManaged),
                        _ => null
                    };
                    if (replacement == null) continue;
                    instruction.OpCode = Mono.Cecil.Cil.OpCodes.Call;
                    instruction.Operand = il.Import(AccessTools.DeclaredMethod(typeof(PatchGeneration), replacement));
                    ++matched;
                }
                if (matched != expected) throw new NotSupportedException("Unrecognized managed detour writer");
            }
        }

        // Capture the pinned manager's actual per-method writer lock. TryEnter avoids a
        // lock-order dependency on independent manipulators, which can call game code.
        private sealed class MethodSite
        {
            private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            private delegate ref SpinLock Writer(MethodDetourInfo info);
            private static readonly FieldInfo State = typeof(MethodDetourInfo).GetField("state", Fields)!;
            private static readonly Writer GetWriter = MakeWriter();
            private static readonly int PrecodeOffset = ReadPrecodeOffset();
            private readonly MethodInfo _method;
            private readonly MethodDetourInfo _info;
            private readonly object _root;
            private readonly FieldInfo _rootDetour, _harmonyHook;
            private readonly MethodPatcher _patcher;
            private readonly bool _requiresHarmony;
            private readonly IntPtr _precode;
            internal MethodSite(MethodInfo method, bool requiresHarmony)
            {
                _method = method;
                _requiresHarmony = requiresHarmony;
                _info = DetourManager.GetDetourInfo(method);
                _patcher = PatchManager.GetMethodPatcher(method);
                var managed = typeof(PatchManager).Assembly.GetType("HarmonyLib.Public.Patching.ManagedMethodPatcher", true)!;
                if (_patcher.GetType() != managed) throw new NotSupportedException();
                _harmonyHook = managed.GetField("ilHook", Fields)!;
                _root = State.FieldType.GetField("detourList", Fields)!.GetValue(State.GetValue(_info))!;
                _rootDetour = _root.GetType().GetField("syncDetour", Fields)!;
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                _precode = method.MethodHandle.GetFunctionPointer();
            }

            private IntPtr CurrentBody() =>
                (ushort)Marshal.ReadInt16(_precode) == 0x25ff && Marshal.ReadInt32(_precode, 2) == PrecodeOffset
                    ? Marshal.ReadIntPtr(_precode + 6 + PrecodeOffset) : IntPtr.Zero;

            internal static bool HasOriginalEntry(MethodBase method)
            {
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                var entry = method.MethodHandle.GetFunctionPointer();
                if ((ushort)Marshal.ReadInt16(entry) != 0x25ff || Marshal.ReadInt32(entry, 2) != PrecodeOffset) return false;
                var body = PlatformTriple.Current.GetNativeMethodBody(method);
                return body != IntPtr.Zero && Marshal.ReadByte(body) != 0xe9 && (ushort)Marshal.ReadInt16(body) != 0x25ff;
            }

            private static Writer MakeWriter()
            {
                var get = new DynamicMethod("GetDetourWriter", typeof(SpinLock).MakeByRefType(),
                    new[] { typeof(MethodDetourInfo) }, typeof(MethodSite), true);
                var il = get.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, State);
                il.Emit(OpCodes.Ldflda, State.FieldType.GetField("detourLock", Fields)!);
                il.Emit(OpCodes.Ret);
                return get.CreateDelegate<Writer>();
            }

            internal bool TryEnter()
            {
                ref var writer = ref GetWriter(_info);
                if (writer.IsHeldByCurrentThread) return false;
                bool taken = false;
                writer.TryEnter(0, ref taken);
                return taken;
            }
            internal void Exit() => GetWriter(_info).Exit();

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static int PrecodeSample(int value) => value + 1;

            private static int ReadPrecodeOffset()
            {
                var handle = typeof(MethodSite).GetMethod(nameof(PrecodeSample), BindingFlags.Static | BindingFlags.NonPublic)!.MethodHandle;
                RuntimeHelpers.PrepareMethod(handle);
                var code = handle.GetFunctionPointer();
                if ((ushort)Marshal.ReadInt16(code) != 0x25ff) throw new NotSupportedException();
                return Marshal.ReadInt32(code, 2);
            }

            internal bool IsStock(bool initial)
            {
                if (_info.Detours.GetEnumerator().MoveNext()) return false;
                var harmony = (ILHook?)_harmonyHook.GetValue(_patcher);
                bool found = false;
                foreach (var hook in _info.ILHooks)
                {
                    if (!ReferenceEquals(hook, harmony?.HookInfo)) return false;
                    found = true;
                }
                if (_requiresHarmony && !found) return false;

                if (!initial) return true;
                // Check for a raw detour installed before this observer started.
                // A MethodHandle usually keeps the same pointer when code is detoured.
                // Check its CLR precode, the actual JIT entry, and the destination of a
                // rel32 or RIP-indirect jump (including its mutable destination cell).
                var cell = CurrentBody();
                if (cell == IntPtr.Zero) return false;
                // CoreCLR can interpose its call-counting stub between the precode and the
                // same JIT body. The pinned runtime's thunk walker knows these CLR stubs.
                var body = PlatformTriple.Current.GetNativeMethodBody(_method);
                if (body == IntPtr.Zero || (cell != body &&
                    (Marshal.ReadByte(cell) == 0xe9 || (ushort)Marshal.ReadInt16(cell) == 0x25ff))) return false;
                var root = (ICoreDetour?)_rootDetour.GetValue(_root);
                long head = Marshal.ReadInt64(body);
                byte op = (byte)head;
                IntPtr indirect = IntPtr.Zero, destination = IntPtr.Zero;
                if (op == 0xe9) destination = body + 5 + (int)(head >> 8);
                else if ((ushort)head == 0x25ff)
                {
                    indirect = body + 6 + (int)(head >> 16);
                    destination = Marshal.ReadIntPtr(indirect);
                }
                if (root?.IsApplied == true)
                {
                    if (destination != PlatformTriple.Current.GetNativeMethodBody(root.Target)) return false;
                }
                else if (found || destination != IntPtr.Zero || indirect != IntPtr.Zero || op == 0xe9) return false;
                return true;
            }
        }

        internal static void Remember(World world, Mob mob, int index, List<Mob> tracked, Dictionary<Mob, int> reverse,
            Dictionary<int, Mob> forward, Level? level, int generation, int token)
        {
            // Certificate construction follows the completed lookup. Inspect managed backing
            // fields only: no extra destroyed, level or virtual pointer read can consume a fault.
            try
            {
                var contract = Volatile.Read(ref s_contract);
                if (contract == null || mob == null || level == null || tracked.Count < 2 || !ReferenceEquals(world, CurrentWorld))
                    return;
                var canonical = tracked[index];
                if (canonical == null || !MapKeys.Read(reverse, canonical, out var id) || id <= 0 ||
                    !MapKeys.Read(forward, id, out var owner) || !ReferenceEquals(owner, canonical) ||
                    !contract.TryRead(world, out var identityPatch, out var levelPatch, out var patchGeneration, out _))
                    return;
                var registry = world.Registry;
                if (registry == null || !registry.MatchesLevel(level, generation, token) || !registry.IsCurrent(tracked))
                    world.Registry = registry = new Registry(world, tracked, level, generation, token);
                if (TryAddress(mob, out var address) && address != IntPtr.Zero && registry.IsUnique(address, index))
                {
                    registry.Aliases.AddOrUpdate(mob, new Entry(registry, index, canonical, id, contract,
                        identityPatch!, levelPatch!, patchGeneration, MapKeys.NetStamp, reverse.Count, forward.Count));
                }
            }
            catch (Exception) { } // A missing backing field or unsupported proxy cannot certify an alias.
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HashlinkObj>k__BackingField")]
        private static extern ref HashlinkObj BackingObject(HaxeProxyBase wrapper);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<HashlinkPointer>k__BackingField")]
        private static extern ref IntPtr BackingPointer(HashlinkObj obj);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryAddress(Mob mob, out IntPtr address)
        {
            address = IntPtr.Zero;
            var backing = BackingObject(mob);
            if (backing == null || backing.GetType() != typeof(HashlinkObject))
                return false;
            // On the pinned concrete type, construction sets the only nonzero address and
            // Detach can only clear it. Distinct nonzero addresses cannot converge later.
            address = BackingPointer(backing);
            return true;
        }

        internal sealed class Registry
        {
            internal readonly World World;
            internal readonly ConditionalWeakTable<Mob, Entry> Aliases = new();
            private readonly Level _level;
            private readonly int _generation, _token, _count;
            private readonly List<Mob>.Enumerator _version;
            private readonly Dictionary<IntPtr, int>? _slots;

            internal Registry(World world, List<Mob> tracked, Level level, int generation, int token)
            {
                World = world;
                _level = level;
                _generation = generation;
                _token = token;
                _count = tracked.Count;
                _version = tracked.GetEnumerator();
                var slots = new Dictionary<IntPtr, int>(_count);
                for (int i = 0; i < _count; ++i)
                {
                    var candidate = tracked[i];
                    if (candidate == null) continue;
                    if (!TryAddress(candidate, out var address)) return;
                    if (address != IntPtr.Zero && !slots.TryAdd(address, i))
                        slots[address] = -1; // Includes dead or wrong-level duplicates that could become eligible.
                }
                _slots = slots;
            }

            internal bool MatchesLevel(Level? level, int generation, int token) =>
                ReferenceEquals(_level, level) && _generation == generation && _token == token;

            internal bool IsCurrent(List<Mob> tracked)
            {
                if (_count != tracked.Count) return false;
                // A copy of the unadvanced enumerator checks List's mutation version in O(1),
                // including index assignments and remove/add pairs at unchanged count.
                var version = _version;
                try { return version.MoveNext(); }
                catch (InvalidOperationException) { return false; }
            }

            internal bool IsUnique(IntPtr address, int index) =>
                _slots != null && _slots.TryGetValue(address, out var slot) && slot == index;
        }

        internal sealed class Entry(Registry registry, int index, Mob canonical, int netId,
            PatchContract contract, Patch identity, Patch level, long patchGeneration, long mapStamp, int reverseCount, int forwardCount)
        {
            internal readonly int Index = index;
            internal readonly Mob Canonical = canonical;
            internal readonly int NetId = netId;

            internal bool SamePatches(Patch nowIdentity, Patch nowLevel, long generation) =>
                patchGeneration == generation && ReferenceEquals(contract, Volatile.Read(ref s_contract)) &&
                ReferenceEquals(identity, nowIdentity) && ReferenceEquals(level, nowLevel);

            internal bool GenerationIsCurrent => PatchGeneration.AllowLookup() && patchGeneration == PatchGeneration.Current;

            internal bool CheckPatches(out bool scanOnly, Dictionary<Mob, int>? repair = null) =>
                contract.TryRead(registry.World, out _, out _, out _, out scanOnly, this, repair);

            internal bool MatchesRegistry(Mob mob, List<Mob> tracked, Dictionary<Mob, int> indices,
                Dictionary<Mob, int> reverse, Dictionary<int, Mob> forward, Level? current, int generation, int token) =>
                ReferenceEquals(registry, CurrentWorld.Registry) && registry.Aliases.TryGetValue(mob, out var entry) &&
                ReferenceEquals(entry, this) && registry.MatchesLevel(current, generation, token) &&
                mapStamp == MapKeys.NetStamp && reverseCount == reverse.Count && forwardCount == forward.Count &&
                !indices.ContainsKey(mob) && registry.IsCurrent(tracked) && (uint)Index < (uint)tracked.Count &&
                ReferenceEquals(tracked[Index], Canonical) && MapKeys.Read(reverse, Canonical, out var id) &&
                id == NetId && MapKeys.Read(forward, id, out var owner) && ReferenceEquals(owner, Canonical);
        }

        // The writers protect the inventory and managed chains. Gate only publishes a
        // result for an unchanged epoch. The native body walker can call arbitrary listeners.
        internal sealed class PatchContract
        {
            private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            private readonly MethodInfo _identity, _level, _compareTarget, _levelTarget, _find;
            private readonly string _owner;
            private readonly object _writer;
            private readonly Dictionary<MethodBase, PatchInfo> _inventory;
            private readonly List<PatchInfo> _mustBeEmpty = new();
            private int _knownCount = -1;
            private readonly MethodSite[] _sites;
            private long _stockGeneration = -1;
            private long _filterGeneration = -1, _rejectedGeneration = -1;

            // An unclaimed write anywhere prevents caching a winner. For a live walk we only
            // need to know whether the current comparator rejects distinct addresses. Verify
            // its actual sites on each new generation, even when aliases cannot be certified.
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            internal bool CanFilter(long generation)
            {
                if (LobbySession.NetRef?.IsHost != false || !PatchGeneration.ChannelsMatch() ||
                    Volatile.Read(ref _rejectedGeneration) == generation) return false;
                if (Volatile.Read(ref _filterGeneration) == generation) return true;
                if (Monitor.IsEntered(_writer) || !Monitor.TryEnter(_writer)) return false;
                int held = 0;
                try
                {
                    for (; held < _sites.Length; ++held)
                        if (!_sites[held].TryEnter()) return false;
                    if (!Validate(generation, null, out _, out _, inspectSites: true))
                    {
                        Volatile.Write(ref _rejectedGeneration, generation);
                        return false;
                    }
                    if (generation != PatchGeneration.Current || !PatchGeneration.ChannelsMatch()) return false;
                    Volatile.Write(ref _filterGeneration, generation);
                    return true;
                }
                catch (Exception) { return false; }
                finally
                {
                    while (held > 0) _sites[--held].Exit();
                    Monitor.Exit(_writer);
                }
            }

            internal PatchContract(MethodInfo identity, MethodInfo level, string owner)
            {
                _identity = identity;
                _level = level;
                _owner = owner;
                var ms = typeof(MobsSynchronization);
                _compareTarget = ms.GetMethod(nameof(MobsSynchronization.AreLikelySameNativeMobProxy), Static)!;
                _levelTarget = ms.GetMethod(nameof(MobsSynchronization.DoesLevelMatchCurrentIdentityLocked), Static)!;
                _find = ms.GetMethod("FindTrackedMobIndexLocked", Static)!;
                _writer = typeof(PatchProcessor).GetField("locker", Static)!.GetValue(null)!;
                _inventory = (Dictionary<MethodBase, PatchInfo>)typeof(PatchManager)
                    .GetField("PatchInfos", Static)!.GetValue(null)!;
                _sites = new[] { new MethodSite(_identity, false), new MethodSite(_compareTarget, true),
                    new MethodSite(_level, false), new MethodSite(_levelTarget, true) };
            }

            internal bool TryRead(World world, out Patch? identity, out Patch? level, out long generation, out bool scanOnly,
                Entry? entry = null, Dictionary<Mob, int>? repair = null)
            {
                identity = level = null;
                generation = 0;
                scanOnly = false;
                if (Monitor.IsEntered(_writer) || !Monitor.TryEnter(_writer)) return false;
                int held = 0;
                try
                {
                    for (; held < _sites.Length; ++held)
                        if (!_sites[held].TryEnter()) return false;
                    for (int attempt = 0; attempt < 2; ++attempt)
                    {
                        generation = PatchGeneration.Current;
                        if (_stockGeneration != generation && !PatchGeneration.AllowLookup()) { scanOnly = true; return false; }
                        if (!PatchGeneration.CanCertify) return false;
                        bool valid = Validate(generation, entry, out identity, out level);
                        // Resolve the dictionary slot outside Gate. Registry Sync prevents another
                        // writer from resizing it. A failed publication removes only a new slot.
                        ref int slot = ref Unsafe.NullRef<int>();
                        bool existed = true;
                        if (valid && repair != null)
                            slot = ref CollectionsMarshal.GetValueRefOrAddDefault(repair, entry!.Canonical, out existed);
                        bool current, verified, sameWorld;
                        lock (PatchGeneration.Gate)
                        {
                            current = generation == PatchGeneration.Current;
                            bool publish = current && valid && PatchGeneration.CanCertify;
                            int previous = 0;
                            if (publish && repair != null)
                            {
                                previous = slot;
                                slot = entry!.Index;
                            }
                            // Transport cuts do not take Gate or registry Sync. Check the captured world
                            // after the tentative repair, while Sync still hides the slot from other lookups.
                            verified = PatchGeneration.ChannelsMatch();
                            sameWorld = ReferenceEquals(world, CurrentWorld);
                            if (publish && verified && sameWorld)
                            {
                                _stockGeneration = generation;
                                return true;
                            }
                            if (publish && repair != null && existed) slot = previous;
                        }
                        if (!existed) repair!.Remove(entry!.Canonical);
                        if (!verified) { PatchGeneration.ChannelFallback(); scanOnly = true; return false; }
                        if (!sameWorld) { scanOnly = true; return false; }
                        if (current) return false;
                    }
                    scanOnly = true;
                    return false;
                }
                catch (Exception) { return false; }
                finally
                {
                    while (held > 0) _sites[--held].Exit();
                    Monitor.Exit(_writer);
                }
            }

            private bool Validate(long generation, Entry? entry, out Patch? identity, out Patch? level, bool inspectSites = false)
            {
                identity = level = null;
                lock (_inventory)
                {
                    // ToPatchInfo only appends. Each existing record's five arrays remain live.
                    if (_knownCount != _inventory.Count)
                    {
                        _mustBeEmpty.Clear();
                        foreach (var pair in _inventory)
                            if (IsDependency(pair.Key)) _mustBeEmpty.Add(pair.Value);
                        _knownCount = _inventory.Count;
                    }
                    foreach (var info in _mustBeEmpty)
                        if (info.prefixes.Length != 0 || HasOtherPatches(info)) return false;
                    identity = SolePrefix(_compareTarget, _identity);
                    level = SolePrefix(_levelTarget, _level);
                }
                if (identity == null || level == null || LobbySession.NetRef?.IsHost != false ||
                    (entry != null && !entry.SamePatches(identity, level, generation))) return false;
                if (inspectSites || _stockGeneration != generation)
                    foreach (var site in _sites)
                        if (!site.IsStock(inspectSites || _stockGeneration < 0)) return false;
                return true;
            }

            private bool IsDependency(MethodBase method)
            {
                var type = method.DeclaringType;
                if (type == null) return false;
                if (method == _find || method == _identity || method == _level) return true;
                if (type == typeof(LobbySession)) return method.Name == "get_NetRef";
                if (type == typeof(NetNode)) return method.Name == "get_IsHost";
                if (type == _identity.DeclaringType)
                    return method.Name == "Field"; // MatchTrackedNativeLevel's live registry reads.
                for (var parent = type.DeclaringType; parent != null; parent = parent.DeclaringType)
                    if (parent == _identity.DeclaringType) return true;
                if (type == typeof(dc.Entity))
                    return method.Name == "get_destroyed" || method.Name == "get__level";
                // The bundled Diag and Frame patches below target inheritance checks and
                // callback addresses. Neither method is reached by a native mob field read.
                if (type.Assembly == typeof(HaxeProxyBase).Assembly)
                    return type.FullName != "HaxeProxy.Runtime.Internals.Inheritance.InheritanceManager" || method.Name != "Check";
                if (type.Assembly == typeof(HashlinkObj).Assembly)
                    return type.FullName != "Hashlink.Wrapper.Callbacks.HlCallback" || method.Name != "get_NativePointer";
                return false;
            }

            private Patch? SolePrefix(MethodInfo target, MethodInfo method)
            {
                if (!_inventory.TryGetValue(target, out var info) || info.prefixes.Length != 1 || HasOtherPatches(info))
                    return null;
                var patch = info.prefixes[0];
                return patch.owner == _owner && patch.PatchMethod == method ? patch : null;
            }

            private static bool HasOtherPatches(PatchInfo info) => info.postfixes.Length != 0 ||
                info.transpilers.Length != 0 || info.finalizers.Length != 0 || info.ilmanipulators.Length != 0;
        }

        // A certifiable Ensure and a rejected cache hit need their original cold/retry
        // getter order. Direct comparisons and repeated uncached walks can filter.
        [ThreadStatic] internal static bool FullWalk;
        internal static bool CanCertify => Volatile.Read(ref s_contract) != null && PatchGeneration.CanCertify;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static bool FilterActive(out long generation)
        {
            generation = -1;
            var contract = Volatile.Read(ref s_contract);
            if (contract == null || FullWalk) return false;
            generation = PatchGeneration.Current;
            try { return contract.CanFilter(generation); }
            catch (Exception) { return false; } // A role getter can itself have been replaced.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool DistinctAddresses(Mob left, Mob right) =>
            !FullWalk && Volatile.Read(ref s_contract) != null && TryAddress(left, out var a) && a != IntPtr.Zero && TryAddress(right, out var b) &&
            b != IntPtr.Zero && a != b && FilterActive(out _);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static int Scan(Mob mob, List<Mob> trackedMobs, Dictionary<Mob, int> MobToId,
            Dictionary<Mob, int> trackedMobIndices)
        {
            // HaxeProxy can expose another managed wrapper for the same native mob. Match it by
            // current level, runtime class and near-identical position. Unlike Mob.__uid, this does
            // not alias every enemy of the same class.
            //
            // Crowded packs used to return -1 on any ambiguity, which made TryGetMobSyncId mint a
            // SECOND NetId for the same native enemy (registry_duplicate_twin / missing_sync_id).
            // Prefer an already-mapped candidate; only reject when several unmapped equals collide.
            var matchedIndex = -1;
            var matchedSyncId = int.MaxValue;
            var matchedHasId = false;
            var unmappedEquals = 0;
            IntPtr address = IntPtr.Zero;
            // The filter checks seven observer channels. Keep tiny registration/retry walks
            // on the live predicate, including the repeated searches after a dead alias.
            long generation = -1;
            if (trackedMobs.Count >= 8 && mob != null && FilterActive(out generation))
                TryAddress(mob, out address);
            for (int i = 0; i < trackedMobs.Count; i++)
            {
                if (address != IntPtr.Zero)
                {
                    // Hold a span only across backing-field reads. A live comparator can change
                    // the list or install another prefix, so reacquire it after each call.
                    var candidates = CollectionsMarshal.AsSpan(trackedMobs);
                    for (; i < candidates.Length; ++i)
                    {
                        var item = candidates[i];
                        if (item == null || !TryAddress(item, out var other) || other == IntPtr.Zero ||
                            other == address || generation != PatchGeneration.Current) break;
                    }
                    if (i == candidates.Length) break;
                }
                var candidate = trackedMobs[i];
                if (!MobsSynchronization.AreLikelySameNativeMobProxy(candidate, mob))
                    continue;

                var hasId = false;
                var candidateSyncId = 0;
                if (candidate != null && MapKeys.Read(MobToId, candidate, out candidateSyncId) && candidateSyncId > 0)
                    hasId = true;
                if (hasId)
                {
                    if (!matchedHasId || candidateSyncId < matchedSyncId)
                    {
                        matchedIndex = i;
                        matchedSyncId = candidateSyncId;
                        matchedHasId = true;
                    }
                    continue;
                }

                if (!matchedHasId)
                {
                    unmappedEquals++;
                    if (matchedIndex < 0)
                        matchedIndex = i;
                }
            }

            if (matchedIndex < 0)
                return -1;

            // Multiple unmapped equals and no mapped owner — refuse rather than guess.
            if (!matchedHasId && unmappedEquals > 1)
                return -1;

            var canonical = trackedMobs[matchedIndex];
            if (canonical != null)
                trackedMobIndices[canonical] = matchedIndex;
            return matchedIndex;
        }
    }

    public partial class MobsSynchronization
    {
        private static int FindEnsuredMobIndexLocked(Mob mob)
        {
            var world = TrackedMobAliasCache.CurrentWorld;
            bool restart;
            try
            {
                var alias = TrackedMobAliasCache.Get(world, mob, trackedMobs, trackedMobIndices, MobToId, IdToMob,
                    currentLevel, s_levelIdentityGeneration, s_levelIdentityToken, out bool scanOnly);
                restart = scanOnly || alias != null;
                if (alias != null && TryUseCachedMobLocked(mob, alias, RegistryMapStampLocked()))
                    return alias.Index;
            }
            catch (Exception) { restart = true; }

            // Only the optional attempt is caught. A rejected comparison has no winner
            // and writes no index. The ordinary live lookup keeps its exception boundary.
            if (restart) TrackedMobAliasCache.Forget(mob);
            int index;
            bool previous = TrackedMobAliasCache.FullWalk;
            try
            {
                TrackedMobAliasCache.FullWalk = previous || restart || TrackedMobAliasCache.CanCertify;
                index = FindTrackedMobIndexLocked(mob);
            }
            finally { TrackedMobAliasCache.FullWalk = previous; }
            if (!restart && index >= 0 && index < trackedMobs.Count && !ReferenceEquals(trackedMobs[index], mob))
                TrackedMobAliasCache.Remember(world, mob, index, trackedMobs, MobToId, IdToMob,
                    currentLevel, s_levelIdentityGeneration, s_levelIdentityToken);
            return index;
        }

        private static (long, int, int, int) RegistryMapStampLocked() =>
            (TrackedMobAliasCache.MapKeys.IndexAccess, trackedMobIndices.Count, MobToId.Count, IdToMob.Count);

        private static bool TryUseCachedMobLocked(Mob mob, TrackedMobAliasCache.Entry alias,
            (long, int, int, int) maps)
        {
            // NativeIdentity translates a dying getter's exception into false. Either
            // false or an escaping exception must restart the scan, even at the last slot.
            return maps == RegistryMapStampLocked() && alias.GenerationIsCurrent &&
                AreLikelySameNativeMobProxy(alias.Canonical, mob) && maps == RegistryMapStampLocked() &&
                s_levelIdentityReady && alias.MatchesRegistry(mob, trackedMobs, trackedMobIndices, MobToId, IdToMob,
                    currentLevel, s_levelIdentityGeneration, s_levelIdentityToken) && alias.CheckPatches(out _, trackedMobIndices);
        }
    }
}
