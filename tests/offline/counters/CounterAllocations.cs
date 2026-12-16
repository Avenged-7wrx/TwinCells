// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using HarmonyLib;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.Utils;

namespace TwinCells.Tests.Offline;

internal static class CounterAllocations
{
    private const int Warmup = 8_000;
    private const int Calls = 20_000;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Declared = Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
    private static readonly MethodInfo FromHandle = typeof(MethodBase).GetMethod(
        nameof(MethodBase.GetMethodFromHandle), new[] { typeof(RuntimeMethodHandle) })!;

    private sealed record Row(int Slot, int Sub, int Module, string Kind, string Patch, string Target)
    {
        public string Id => $"{Slot}/{Sub}";

        public static Row[] Read(string[] lines) => lines
            .Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => line.Split('\t'))
            .Where(c => c[3] is "prefix" or "postfix" or "finalizer" &&
                int.TryParse(c[1], NumberStyles.None, CultureInfo.InvariantCulture, out int sub) && sub > 0)
            .Select(c => new Row(int.Parse(c[0], CultureInfo.InvariantCulture), int.Parse(c[1], CultureInfo.InvariantCulture),
                int.Parse(c[2][..2], CultureInfo.InvariantCulture), c[3], c[4], c[5]))
            .ToArray();
    }

    public static void Run(string dll, string refs, bool baseline)
    {
        var dirs = new[] { refs, Path.GetDirectoryName(dll)! };
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = dirs.Select(dir => Path.Combine(dir, name.Name + ".dll")).FirstOrDefault(File.Exists);
            return path == null ? null : context.LoadFromAssemblyPath(path);
        };
        var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
        AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(refs, "HaxeProxy.dll"));
        Console.WriteLine($"runtime={Environment.Version} x64={Environment.Is64BitProcess} Harmony={typeof(Harmony).Assembly.GetName().Version} calls={Calls} warmup={Warmup}");
        new Harness(mod, baseline).Run();
    }

    private sealed class Harness
    {
        private readonly Assembly _mod;
        private readonly bool _baseline;
        private readonly Type _hub;
        private readonly Type _moduleId;
        private readonly Func<int, int, long> _read;
        private readonly Func<int, long> _readTotal;
        private readonly Func<MethodBase, string> _targetKey;
        private readonly Row[] _rows;
        private readonly Harmony _actual = new("twincells.offline.allocation.entry");
        private readonly Harmony _originalStub = new("twincells.offline.allocation.stub");
        private readonly Harmony _bodyOnly = new("twincells.offline.allocation.body");

        public Harness(Assembly mod, bool baseline)
        {
            _mod = mod;
            _baseline = baseline;
            _hub = mod.GetType("TwinCells.Platform.HookHub", true)!;
            _moduleId = mod.GetType("TwinCells.Platform.ModuleId", true)!;
            var counters = mod.GetType("TwinCells.Platform.PatchCounters", true)!;
            _read = counters.GetMethod("Read", new[] { typeof(int), typeof(int) })!.CreateDelegate<Func<int, int, long>>();
            _readTotal = counters.GetMethod("Read", new[] { typeof(int) })!.CreateDelegate<Func<int, long>>();
            _targetKey = _hub.GetMethod("TargetKey")!.CreateDelegate<Func<MethodBase, string>>();
            using var stream = mod.GetManifestResourceStream("TwinCells.PatchMethods.tsv")!;
            using var reader = new StreamReader(stream);
            string[] lines = reader.ReadToEnd().Replace("\r\n", "\n").Split('\n');
            var layout = mod.GetType("TwinCells.Platform.PatchCounterLayout", true)!.GetMethod("Parse")!.Invoke(null, new object[] { lines });
            counters.GetMethod("Configure", Static)!.Invoke(null, new[] { layout, (object)false });
            _rows = Row.Read(lines);
            Require(_rows.Length == 50 && _rows.Select(row => row.Id).Distinct().Count() == 50, "expected 50 generated sub-slots");
        }

        public void Run()
        {
            Console.WriteLine("slot/sub\tpatch\ttarget\toriginal\tdirect bytes\tdirect control bytes\tharmony bytes\tharmony control bytes");
            foreach (var group in _rows.GroupBy(row => row.Module))
            {
                object module = Enum.ToObject(_moduleId, group.Key);
                _hub.GetMethod("Begin", Static)!.Invoke(null, new[] { module });
                try
                {
                    foreach (var row in group)
                    {
                        try { CheckRow(module, row); }
                        catch (Exception ex) { throw new InvalidOperationException($"{row.Id} {row.Patch} on {row.Target}", ex); }
                    }
                }
                finally
                {
                    _hub.GetMethod("Rollback", Static)!.Invoke(null, new[] { module });
                }
            }
            Console.WriteLine("PASS CounterAllocations.TestAllEntries: 50 direct and 50 Harmony paths");
        }

        private void CheckRow(object module, Row row)
        {
            MethodBase target = ResolveTarget(row.Target);
            var (typeName, methodName) = SplitKey(row.Patch);
            var owner = _mod.GetType(typeName, true)!;
            string counterParam = _baseline ? "__originalMethod" : "__tcCounterSub";
            Type counterType = _baseline ? typeof(MethodBase) : typeof(int);
            var body = owner.GetMethods(Declared).Single(m => m.Name == methodName && m.IsStatic &&
                m.GetParameters().LastOrDefault() is { } p && p.Name == counterParam && p.ParameterType == counterType);
            var entry = _baseline ? body : owner.GetMethod($"__tcCounter_{methodName}_{row.Sub}", Declared)!;
            Require(entry != null && entry.GetParameters().Any(p => p.Name == "__originalMethod") == _baseline,
                $"{row.Id}: wrong entry signature");
            var control = CopyWithoutCounter(body, row.Slot);
            var fixture = new CounterAllocationFixture(_mod, target, methodName);
            var directCall = MakeCall(entry!, fixture.PatchArgs(entry!), target, injectOriginal: _baseline);
            var directControl = MakeCall(control, fixture.PatchArgs(control), target, injectOriginal: false);

            var stub = new HarmonyMethod(typeof(CounterAllocations), nameof(EmptyOriginal));
            bool useOriginal = fixture.UseOriginal;
            long direct, directBody, harmony, harmonyBody;
            try
            {
                if (!useOriginal)
                    _originalStub.Patch(target, transpiler: stub);
                var patch = new HarmonyMethod(body);
                _hub.GetMethod("Patch")!.Invoke(null, new object?[] { module, _actual, target,
                    Pick(row.Kind, "prefix", patch), Pick(row.Kind, "postfix", patch), null, Pick(row.Kind, "finalizer", patch) });
                var info = Harmony.GetPatchInfo(target)!;
                var installed = row.Kind switch
                {
                    "prefix" => info.Prefixes,
                    "postfix" => info.Postfixes,
                    _ => info.Finalizers
                };
                Require(installed.Single(p => p.owner == _actual.Id).PatchMethod == entry, $"{row.Id}: HookHub installed another entry");
                direct = Measure(row, "direct", directCall, count: true);
                directBody = Measure(row, "direct body", directControl, count: false);
                harmony = Measure(row, "Harmony", MakeTargetCall(target, fixture), count: true);

                var remove = _hub.GetMethod("Unpatch", new[] { _moduleId, typeof(Harmony), typeof(MethodBase), typeof(MethodInfo) })!;
                remove.Invoke(null, new object[] { module, _actual, target, body });
                var controlPatch = new HarmonyMethod(control);
                _bodyOnly.Patch(target, Pick(row.Kind, "prefix", controlPatch), Pick(row.Kind, "postfix", controlPatch),
                    finalizer: Pick(row.Kind, "finalizer", controlPatch));
                harmonyBody = Measure(row, "Harmony body", MakeTargetCall(target, fixture), count: false);
            }
            finally
            {
                _bodyOnly.Unpatch(target, HarmonyPatchType.All, _bodyOnly.Id);
                _actual.Unpatch(target, HarmonyPatchType.All, _actual.Id);
                if (!useOriginal)
                    _originalStub.Unpatch(target, HarmonyPatchType.All, _originalStub.Id);
            }

            Console.WriteLine($"{row.Id}\t{row.Patch}\t{row.Target}\t{(useOriginal ? "real" : "inert")}\t{direct}\t{directBody}\t{harmony}\t{harmonyBody}");
            Require(_baseline ? direct > directBody && harmony > harmonyBody : direct == directBody && harmony == harmonyBody,
                $"{row.Id} {row.Patch}: unexpected allocation delta (direct {direct - directBody}, Harmony {harmony - harmonyBody} bytes/{Calls} calls)");
        }

        private MethodBase ResolveTarget(string key)
        {
            if (key.StartsWith("dccm:", StringComparison.Ordinal))
            {
                var (typeName, member) = SplitKey(key[5..]);
                int paren = member.IndexOf('(');
                return (MethodBase)_hub.GetMethod("Dccm")!.Invoke(null, new object[] { typeName, member[..paren], member[(paren + 1)..^1] })!;
            }
            var (originalType, originalMember) = SplitKey(key);
            var type = _mod.GetType(originalType, true)!;
            return originalMember.StartsWith(".ctor(", StringComparison.Ordinal)
                ? type.GetConstructors(Declared).Single(m => _targetKey(m) == key)
                : type.GetMethods(Declared).Single(m => _targetKey(m) == key);
        }

        private long Measure(Row row, string path, Action call, bool count)
        {
            long initial = _read(row.Slot, row.Sub);
            long total = _readTotal(row.Slot);
            for (int i = 0; i < Warmup; i++)
                call();
            int calls = Warmup + Calls;
            int fullCollections = GC.CollectionCount(2);
            long bytes = AllocatedInCalls(call);
            if (GC.CollectionCount(2) != fullCollections)
            {
                // A full collection can invalidate weak runtime caches in only one arm.
                // Repeat the entire window without a collection and retain the exact byte check.
                if (!GC.TryStartNoGCRegion(bytes + (16L << 20)))
                    throw new InvalidOperationException($"{row.Id} {path}: could not isolate the allocation window");
                try { bytes = AllocatedInCalls(call); }
                finally { GC.EndNoGCRegion(); }
                calls += Calls;
            }
            int expected = count ? calls : 0;
            Require(_read(row.Slot, row.Sub) - initial == expected && _readTotal(row.Slot) - total == expected,
                $"{row.Id} {path}: unexpected counter delta");
            return bytes;
        }

        private static long AllocatedInCalls(Action call)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++)
                call();
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
    }

    private static (string Type, string Member) SplitKey(string key)
    {
        int sep = key.IndexOf("::", StringComparison.Ordinal);
        return (key[..sep].Replace('/', '+'), key[(sep + 2)..]);
    }

    private static HarmonyMethod? Pick(string kind, string wanted, HarmonyMethod method) => kind == wanted ? method : null;

    private static MethodInfo CopyWithoutCounter(MethodInfo body, int slot)
    {
        using var copy = new DynamicMethodDefinition(body);
        var parameters = copy.Definition.Parameters;
        var counter = parameters[^1];
        var il = copy.Definition.Body.Instructions;
        Require(il.Count > 3 && il[0].MatchLdcI4(slot) && il[1].MatchLdarg(counter.Index) && il[2].OpCode == Mono.Cecil.Cil.OpCodes.Call &&
            il[2].Operand is MethodReference hit && hit.DeclaringType.FullName == "TwinCells.Platform.PatchCounters" &&
            hit.Name == "Hit" && hit.Parameters.Count == 2 && hit.Parameters[1].ParameterType.FullName == counter.ParameterType.FullName,
            $"{body.Name}: expected the generated counter prologue");
        Require(!il.Skip(3).Any(i => i.MatchLdarg(counter.Index) || ReferenceEquals(i.Operand, counter)),
            $"{body.Name}: gameplay body uses its counter parameter");
        for (int i = 0; i < 3; i++)
            il.RemoveAt(0);
        parameters.RemoveAt(parameters.Count - 1);
        // Harmony needs a declaring type on the control patch (for example, to bind __state).
        return DMDCecilGenerator.Generate(copy);
    }

    private static IEnumerable<CodeInstruction> EmptyOriginal(MethodBase original)
    {
        if (original is MethodInfo { ReturnType: var result } && result != typeof(void))
        {
            if (!result.IsValueType && !result.IsByRef && !result.IsPointer)
                yield return new CodeInstruction(OpCodes.Ldnull);
            else if (result == typeof(bool))
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
            else
                throw new InvalidOperationException($"no inert return for {original}");
        }
        yield return new CodeInstruction(OpCodes.Ret);
    }

    private static Action MakeTargetCall(MethodBase target, CounterAllocationFixture fixture) =>
        MakeCall(target, fixture.TargetArgs, target, injectOriginal: false);

    // Resolve recipes and bind reusable arguments before warmup. The timed loop only makes typed calls.
    private static Action MakeCall(MethodBase callee, object?[] args, MethodBase original, bool injectOriginal)
    {
        var thunk = new DynamicMethod("Call_" + callee.Name, typeof(void), new[] { typeof(object[]) }, true);
        var il = thunk.GetILGenerator();
        int index = 0;
        if (!callee.IsStatic)
            LoadValue(il, callee.DeclaringType!, args, index++);
        foreach (var p in callee.GetParameters())
        {
            if (injectOriginal && p.Name == "__originalMethod")
            {
                if (original is ConstructorInfo ctor)
                    il.Emit(OpCodes.Ldtoken, ctor);
                else
                    il.Emit(OpCodes.Ldtoken, (MethodInfo)original);
                il.Emit(OpCodes.Call, FromHandle);
            }
            else if (p.ParameterType.IsByRef)
            {
                var type = p.ParameterType.GetElementType()!;
                var local = il.DeclareLocal(type);
                LoadValue(il, type, args, index);
                il.Emit(OpCodes.Stloc, local);
                il.Emit(OpCodes.Ldloca, local);
            }
            else
                LoadValue(il, p.ParameterType, args, index);
            index++;
        }
        if (callee is ConstructorInfo constructor)
            il.Emit(OpCodes.Call, constructor);
        else
            il.Emit(OpCodes.Call, (MethodInfo)callee);
        if (callee is MethodInfo method && method.ReturnType != typeof(void))
            il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        return (Action)thunk.CreateDelegate(typeof(Action), args);
    }

    private static void LoadValue(ILGenerator il, Type type, object?[] args, int index)
    {
        if (args[index] != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(type.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, type);
        }
        else if (type.IsValueType)
        {
            il.Emit(OpCodes.Ldloc, il.DeclareLocal(type));
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
