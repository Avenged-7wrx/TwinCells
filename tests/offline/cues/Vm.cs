// Runs functions of the pinned game on inert objects. Constants, registers, branches, captured values and virtual calls are the game's
// own. An object keeps its fields by name, also where the product reads them through a proxy. A call that no row needs returns an
// empty object of its type, and Modelled holds the ones that matter. A null that the game would follow ends as in the game: Null access.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HashlinkNET.Bytecode;
using Arr = dc.hl.types.ArrayObj;
using Type = System.Type;

public sealed class NullAccess : Exception
{
    public static readonly System.Collections.Generic.List<string> All = new(); // also those that a hook of the mod has caught
    public NullAccess(string text) : base("Null access " + text) => All.Add(Message);
}

public static class Vm
{
    public sealed record Closure(int Id, object? Self);
    public sealed class Thing { public string Type = ""; public override string ToString() => Type; }
    public sealed class Value { public int Index; public object?[] Args = Array.Empty<object?>(); }
    private sealed class Cell { public object?[] Regs = null!; public int At; }

    private static HlCode code = null!;
    private static readonly Dictionary<string, HlTypeObj> types = new();
    private static readonly Dictionary<int, string> names = new();
    private static readonly Dictionary<string, int> ids = new();
    private static readonly Dictionary<HlTypeObj, HlObjField[]> layouts = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<int, object?> globals = new();
    private static readonly ConditionalWeakTable<object, Dictionary<string, object?>> heap = new();
    private static readonly Dictionary<string, dc.String> texts = new();
    private static readonly Assembly proxies = typeof(dc.Entity).Assembly;

    public static readonly Dictionary<int, Func<object?[], object?>> Modelled = new();
    public static readonly HashSet<int> Native = new();                  // called functions that run from their bytecode
    public static readonly HashSet<string> Empty = new();                // reference fields that a constructor leaves null
    public static readonly Dictionary<string, object> Defaults = new();  // what the constructor of an inert object has written
    public static readonly SortedDictionary<string, int> Inert = new();
    private static int depth;

    public static void Load(HlCode bytecode)
    {
        code = bytecode;
        foreach (var type in code.Types)
            if (type is HlTypeWithObj { Obj: { } obj }) types[obj.Name] = obj;
        foreach (var obj in types.Values)
        {
            foreach (var proto in obj.Protos) Name(proto.FIndex, obj.Name + "." + proto.Name);
            var fields = Layout(obj);
            foreach (var binding in obj.Bindings) Name(binding.FunctionIndex, obj.Name + "." + fields[binding.FieldIndex].Name);
        }
        foreach (var native in code.Natives) Name(native.NativeIndex, native.Lib + ":" + native.Name);
        foreach (var constant in code.Constants)
            if (code.Globals[constant.GlobalIndex].Value is HlTypeWithObj { Obj.Name: "String" })
                globals[constant.GlobalIndex] = code.GetUString(constant.Fields[0]);
        static void Name(int id, string name) { names[id] = name; ids[name] = id; }
    }

    public static int Id(string name) => ids.TryGetValue(name, out int id) ? id : throw new MissingMethodException(name);
    public static string NameOf(int id) => names.GetValueOrDefault(id, "") + "#" + id;
    public static IEnumerable<string> Names => ids.Keys;
    public static void Model(string name, Func<object?[], object?> body) => Modelled[Id(name)] = body;

    private static HlObjField[] Layout(HlTypeObj obj)
    {
        if (layouts.TryGetValue(obj, out var all)) return all;
        var parent = obj.Super?.Value is HlTypeWithObj { Obj: { } super } ? Layout(super) : Array.Empty<HlObjField>();
        return layouts[obj] = parent.Concat(obj.Fields).ToArray();
    }

    // Objects.
    public static object New(string type)
    {
        var proxy = proxies.GetType("dc." + type);
        object made = proxy is { IsAbstract: false, ContainsGenericParameters: false } && !type.Contains('$') ? Blank(proxy) : new Thing { Type = type };
        if (Class(type) is { } obj)
            for (var at = obj; at != null; at = (at.Super?.Value as HlTypeWithObj)?.Obj)
                foreach (var field in at.Fields)
                    if (Defaults.TryGetValue(field.Name, out var value)) Of(made)[field.Name] = value;
        return made;
    }
    public static T New<T>() where T : class => (T)New(typeof(T).FullName![3..]);
    private static object Blank(Type type)
    {
        var made = RuntimeHelpers.GetUninitializedObject(type);
        GC.SuppressFinalize(made);
        return made;
    }
    private static HlTypeObj? Class(string name) => types.GetValueOrDefault(name);
    public static string TypeOf(object o) => o switch
    {
        Thing thing => thing.Type, string => "String", _ => (o.GetType().FullName ?? "")[(o.GetType().FullName!.StartsWith("dc.") ? 3 : 0)..]
    };
    public static bool Is(object? o, string type)
    {
        for (var at = o == null ? null : Class(TypeOf(o)); at != null; at = (at.Super?.Value as HlTypeWithObj)?.Obj)
            if (at.Name == type) return true;
        return false;
    }
    public static Dictionary<string, object?> Of(object o) => heap.GetValue(o, static _ => new());
    public static List<object?> List(object array) =>
        (List<object?>)(Of(array).TryGetValue("$list", out var list) ? list! : Of(array)["$list"] = new List<object?>());
    public static Dictionary<object, object?> Map(object map) =>
        (Dictionary<object, object?>)(Of(map).TryGetValue("$map", out var rows) ? rows! : Of(map)["$map"] = new Dictionary<object, object?>());
    public static Arr Array_(params object?[] items)
    {
        var made = New<Arr>();
        List(made).AddRange(items);
        return made;
    }

    // Fields.
    public static object? Read(object o, string name, HlType type)
    {
        if (name is "length" or "array" or "bytes" && o is not Thing && o.GetType().Name.StartsWith("Array")) return name == "length" ? List(o).Count : List(o);
        var fields = Of(o);
        if (fields.TryGetValue(name, out var value)) return value;
        if (Empty.Contains(name) || type.Kind == HlTypeKind.Fun) return null;
        value = Inertly(type);
        if (value is not null and not int and not double and not bool) fields[name] = value;
        return value;
    }
    public static object Make(object owner, string field)
    {
        for (var at = Class(TypeOf(owner)); at != null; at = (at.Super?.Value as HlTypeWithObj)?.Obj)
            if (at.Fields.FirstOrDefault(f => f.Name == field) is { } found) return Inertly(found.Type.Value)!;
        throw new MissingFieldException(TypeOf(owner), field);
    }
    // An object of this type that knows nothing.
    private static object? Inertly(HlType type) => type.Kind switch
    {
        HlTypeKind.Void or HlTypeKind.Fun => null,
        HlTypeKind.UI8 or HlTypeKind.UI16 or HlTypeKind.I32 or HlTypeKind.I64 => 0,
        HlTypeKind.F32 or HlTypeKind.F64 => 0d,
        HlTypeKind.Bool => false,
        HlTypeKind.Enum => new Value(),
        HlTypeKind.Null or HlTypeKind.Dyn => null,
        _ when type is HlTypeWithObj { Obj.Name: "String" } => "",
        _ when type is HlTypeWithObj { Obj: { } obj } => New(obj.Name),
        _ => new Thing { Type = type.Kind.ToString() }
    };

    // Proxies. A field of the game's object reads and writes the same row as the bytecode.
    public static T Get<T>(object owner, string name)
    {
        if (name == "length" && owner is dc.hl.types.ArrayBase) return (T)(object)List(owner).Count;
        if (!Of(owner).TryGetValue(name, out var value) || value == null) return default!;
        if (value is string text && typeof(T) == typeof(dc.String)) return (T)(object)Text(text);
        if (value is T same) return same;
        if (Nullable.GetUnderlyingType(typeof(T)) is { } inner) return (T)Convert.ChangeType(value, inner);
        if (typeof(T).IsPrimitive) return (T)Convert.ChangeType(value, typeof(T));
        if (value is Closure or Thing or Value) return default!; // the product asks only whether there is one
        throw new InvalidCastException($"{TypeOf(owner)}.{name} is {value.GetType()}, wanted {typeof(T)}");
    }
    public static void Set<T>(object owner, T value, string name) => Of(owner)[name] = value is dc.String text ? text.ToString() : value;
    public static dc.String Text(string text)
    {
        if (!texts.TryGetValue(text, out var made))
        {
            texts[text] = made = (dc.String)Blank(typeof(dc.String));
            Of(made)["$text"] = text;
        }
        return made;
    }
    public static IEnumerable<CodeInstruction> FieldBody(MethodBase __originalMethod)
    {
        var method = (MethodInfo)__originalMethod;
        bool get = method.Name.StartsWith("get_", StringComparison.Ordinal);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        if (!get) yield return new CodeInstruction(OpCodes.Ldarg_1);
        yield return new CodeInstruction(OpCodes.Ldstr, method.Name[4..]);
        yield return new CodeInstruction(OpCodes.Call, typeof(Vm).GetMethod(get ? nameof(Get) : nameof(Set))!
            .MakeGenericMethod(get ? method.ReturnType : method.GetParameters()[0].ParameterType));
        yield return new CodeInstruction(OpCodes.Ret);
    }

    // Calls.
    public static object? Call(int id, params object?[] args)
    {
        if (Modelled.TryGetValue(id, out var model)) return model(args);
        return Native.Contains(id) ? Run(id, 0, int.MaxValue, args) : Skip(id);
    }
    public static object? Call(string name, params object?[] args) => Call(Id(name), args);
    public static object? Invoke(object? closure, params object?[] args)
    {
        if (closure is Action managed) { managed(); return null; }
        var made = (Closure)closure!;
        var all = made.Self == null ? args : args.Prepend(made.Self).ToArray();
        if (Modelled.TryGetValue(made.Id, out var model)) return model(all);
        return code.GetFunctionById(made.Id) == null ? Skip(made.Id) : Run(made.Id, 0, int.MaxValue, all);
    }
    // The override that the object of this row has.
    public static object? Virtual(object self, string method, params object?[] args)
    {
        for (var at = Class(TypeOf(self)); at != null; at = (at.Super?.Value as HlTypeWithObj)?.Obj)
            if (at.Protos.FirstOrDefault(p => p.Name == method) is { } proto) return Call(proto.FIndex, args.Prepend(self).ToArray());
        throw new MissingMethodException(TypeOf(self), method);
    }
    private static object? Skip(int id)
    {
        var name = NameOf(id);
        Inert[name] = Inert.GetValueOrDefault(name) + 1;
        var type = code.GetFunctionById(id)?.Type.Value ?? code.Natives.FirstOrDefault(n => n.NativeIndex == id)?.Type.Value;
        return type is HlTypeWithFun { FunctionDescription.ReturnType.Value: { } result } ? Inertly(result) : null;
    }
    private static object? Dispatch(object? self, int proto, object?[] args)
    {
        for (var at = Class(TypeOf(self!)); at != null; at = (at.Super?.Value as HlTypeWithObj)?.Obj)
            foreach (var row in at.Protos)
                if (row.PIndex == proto) return Call(row.FIndex, args);
        return null;
    }

    private static string FieldName(HlType type, int index) => type switch
    {
        HlTypeWithObj { Obj: { } obj } => Layout(obj)[index].Name,
        HlTypeWithVirtual { Virtual: { } row } => row.Fields[index].Name,
        _ => throw new NotSupportedException("field of " + type.Kind)
    };
    private static HlType FieldType(HlType type, int index) => type is HlTypeWithObj { Obj: { } obj } ? Layout(obj)[index].Type.Value :
        ((HlTypeWithVirtual)type).Virtual.Fields[index].Type.Value;

    // The opcodes from..to of one function, for a step inside a long body.
    public static object? Run(int id, int from, int to, params object?[] args)
    {
        if (++depth > 60) throw new InvalidOperationException("too deep in " + NameOf(id));
        try { return Body(code.GetFunctionById(id), from, to, args); }
        finally { depth--; }
    }

    private static object? Body(HlFunction function, int from, int to, object?[] args)
    {
        var ops = function.Opcodes;
        var locals = function.LocalVariables;
        var r = new object?[locals.Length];
        for (int i = 0; i < r.Length; i++) r[i] = locals[i].Value.Kind switch
        {
            HlTypeKind.F32 or HlTypeKind.F64 => 0d, HlTypeKind.Bool => false,
            HlTypeKind.UI8 or HlTypeKind.UI16 or HlTypeKind.I32 or HlTypeKind.I64 => 0, _ => null
        };
        for (int i = 0; i < args.Length && i < r.Length; i++) r[i] = Fit(locals[i].Value, args[i]);
        for (int pc = from, steps = 0; pc < ops.Length; pc++)
        {
            if (pc > to) return null;
            if (++steps > 200000) throw new InvalidOperationException("endless loop in " + NameOf(function.FunctionIndex));
            var op = ops[pc];
            var a = op.Parameters.ToArray();
            int d = a.Length == 0 ? 0 : a[0];
            HlType T(int register) => locals[register].Value;
            bool Whole(int register) => T(register).Kind is HlTypeKind.I32 or HlTypeKind.UI8 or HlTypeKind.UI16 or HlTypeKind.I64;
            int I(int i) => Convert.ToInt32(r[a[i]]);
            double D(int i) => Convert.ToDouble(r[a[i]]);
            object Owner(int register, int field) => r[register] ?? throw new NullAccess($".{FieldName(T(register), field)} in {NameOf(function.FunctionIndex)}:{pc}");
            object?[] Args(int start) => a.Skip(start).Select(i => r[i]).ToArray();
            void Put(object? value) => r[d] = Fit(T(d), value);
            switch (op.Kind)
            {
                case HlOpcodeKind.Label: case HlOpcodeKind.Nop: case HlOpcodeKind.Trap: case HlOpcodeKind.EndTrap: case HlOpcodeKind.Assert: break;
                case HlOpcodeKind.NullCheck:
                    if (r[d] == null)
                    {
                        // The game names the field that it wanted next.
                        string wanted = ops.Skip(pc + 1).Where(o => o.Kind == HlOpcodeKind.Field && o.Parameters.ToArray()[1] == d)
                            .Select(o => "." + FieldName(T(d), o.Parameters.ToArray()[2]) + " ").FirstOrDefault("");
                        throw new NullAccess($"{wanted}in {NameOf(function.FunctionIndex)}:{pc}");
                    }
                    break;
                case HlOpcodeKind.Null: r[d] = null; break;
                case HlOpcodeKind.Mov: case HlOpcodeKind.ToDyn: case HlOpcodeKind.ToVirtual: case HlOpcodeKind.UnsafeCast: case HlOpcodeKind.SafeCast:
                    Put(r[a[1]]); break;
                case HlOpcodeKind.Int: r[d] = code.Ints[a[1]]; break;
                case HlOpcodeKind.Float: r[d] = code.Floats[a[1]]; break;
                case HlOpcodeKind.Bool: r[d] = a[1] != 0; break;
                case HlOpcodeKind.String: r[d] = code.GetUString(a[1]); break;
                case HlOpcodeKind.Type: r[d] = code.GetHlType(a[1]); break;
                case HlOpcodeKind.GetGlobal: r[d] = Global(a[1]); break;
                case HlOpcodeKind.SetGlobal: globals[d] = r[a[1]]; break;
                case HlOpcodeKind.GetThis: Put(Read(r[0]!, FieldName(T(0), a[1]), FieldType(T(0), a[1]))); break;
                case HlOpcodeKind.SetThis: Of(r[0]!)[FieldName(T(0), d)] = r[a[1]]; break;
                case HlOpcodeKind.Field: Put(Read(Owner(a[1], a[2]), FieldName(T(a[1]), a[2]), FieldType(T(a[1]), a[2]))); break;
                case HlOpcodeKind.SetField: Of(Owner(d, a[1]))[FieldName(T(d), a[1])] = r[a[2]]; break;
                case HlOpcodeKind.DynGet: r[d] = Of(r[a[1]]!).GetValueOrDefault(code.GetUString(a[2])); break;
                case HlOpcodeKind.DynSet: Of(r[d]!)[code.GetUString(a[1])] = r[a[2]]; break;
                case HlOpcodeKind.GetArray: Put(((List<object?>)r[a[1]]!)[I(2)]); break;
                case HlOpcodeKind.SetArray: ((List<object?>)r[d]!)[I(1)] = r[a[2]]; break;
                case HlOpcodeKind.ArraySize: r[d] = ((List<object?>)r[a[1]]!).Count; break;
                // Every array of numbers here has elements of one size, which the shift in front of the access has multiplied in.
                case HlOpcodeKind.GetMem: Put(((List<object?>)r[a[1]]!)[I(2) >> (Whole(d) ? 2 : 3)]); break;
                case HlOpcodeKind.SetMem: ((List<object?>)r[d]!)[I(1) >> (Whole(a[2]) ? 2 : 3)] = r[a[2]]; break;
                case HlOpcodeKind.Ref: r[d] = new Cell { Regs = r, At = a[1] }; break;
                case HlOpcodeKind.Unref: Put(r[a[1]] is Cell cell ? cell.Regs[cell.At] : r[a[1]]); break;
                case HlOpcodeKind.Setref: { var target = (Cell)r[d]!; target.Regs[target.At] = r[a[1]]; break; }
                case HlOpcodeKind.Incr: r[d] = I(0) + 1; break;
                case HlOpcodeKind.Decr: r[d] = I(0) - 1; break;
                case HlOpcodeKind.Neg: r[d] = Whole(d) ? -I(1) : -D(1); break;
                case HlOpcodeKind.Not: r[d] = !(bool)r[a[1]]!; break;
                case HlOpcodeKind.Add: r[d] = Whole(d) ? I(1) + I(2) : D(1) + D(2); break;
                case HlOpcodeKind.Sub: r[d] = Whole(d) ? I(1) - I(2) : D(1) - D(2); break;
                case HlOpcodeKind.Mul: r[d] = Whole(d) ? unchecked(I(1) * I(2)) : D(1) * D(2); break;
                case HlOpcodeKind.SDiv: r[d] = Whole(d) ? (I(2) == 0 ? 0 : I(1) / I(2)) : D(1) / D(2); break;
                case HlOpcodeKind.SMod: r[d] = Whole(d) ? (I(2) == 0 ? 0 : I(1) % I(2)) : D(1) % D(2); break;
                case HlOpcodeKind.And: r[d] = I(1) & I(2); break;
                case HlOpcodeKind.Or: r[d] = I(1) | I(2); break;
                case HlOpcodeKind.Xor: r[d] = I(1) ^ I(2); break;
                case HlOpcodeKind.Shl: r[d] = I(1) << I(2); break;
                case HlOpcodeKind.SShr: r[d] = I(1) >> I(2); break;
                case HlOpcodeKind.UShr: r[d] = (int)((uint)I(1) >> I(2)); break;
                case HlOpcodeKind.ToSFloat: r[d] = D(1); break;
                case HlOpcodeKind.ToInt: r[d] = (int)D(1); break;
                case HlOpcodeKind.JAlways: pc += d; break;
                case HlOpcodeKind.JTrue: if ((bool)r[d]!) pc += a[1]; break;
                case HlOpcodeKind.JFalse: if (!(bool)r[d]!) pc += a[1]; break;
                case HlOpcodeKind.JNull: if (r[d] == null) pc += a[1]; break;
                case HlOpcodeKind.JNotNull: if (r[d] != null) pc += a[1]; break;
                case HlOpcodeKind.JEq: if (Same(r[d], r[a[1]])) pc += a[2]; break;
                case HlOpcodeKind.JNotEq: if (!Same(r[d], r[a[1]])) pc += a[2]; break;
                case HlOpcodeKind.JULt: if ((uint)I(0) < (uint)I(1)) pc += a[2]; break;
                case HlOpcodeKind.JUGte: if ((uint)I(0) >= (uint)I(1)) pc += a[2]; break;
                case HlOpcodeKind.JSLt: if (D(0) < D(1)) pc += a[2]; break;
                case HlOpcodeKind.JSGte: if (D(0) >= D(1)) pc += a[2]; break;
                case HlOpcodeKind.JSGt: if (D(0) > D(1)) pc += a[2]; break;
                case HlOpcodeKind.JSLte: if (D(0) <= D(1)) pc += a[2]; break;
                case HlOpcodeKind.JNotLt: if (!(D(0) < D(1))) pc += a[2]; break;
                case HlOpcodeKind.JNotGte: if (!(D(0) >= D(1))) pc += a[2]; break;
                case HlOpcodeKind.Switch: if ((uint)I(0) < (uint)a[1]) pc += a[3 + I(0)]; break;
                case HlOpcodeKind.New: r[d] = T(d) is HlTypeWithObj { Obj: { } made } ? New(made.Name) : new Thing { Type = T(d).Kind.ToString() }; break;
                case HlOpcodeKind.EnumAlloc: r[d] = new Value { Index = a[1], Args = new object?[Constructor(T(d), a[1]).Params.Length] }; break;
                case HlOpcodeKind.MakeEnum: r[d] = new Value { Index = a[1], Args = Args(3) }; break;
                case HlOpcodeKind.EnumIndex: r[d] = (r[a[1]] as Value)?.Index ?? 0; break;
                case HlOpcodeKind.EnumField: Put((r[a[1]] as Value ?? throw new NullAccess($"in {NameOf(function.FunctionIndex)}:{pc}")).Args[a[3]]); break;
                case HlOpcodeKind.SetEnumField: ((Value)r[d]!).Args[a[1]] = r[a[2]]; break;
                case HlOpcodeKind.StaticClosure: r[d] = new Closure(a[1], null); break;
                case HlOpcodeKind.InstanceClosure: r[d] = new Closure(a[1], r[a[2]]); break;
                case HlOpcodeKind.VirtualClosure: r[d] = new Closure(Found(r[a[1]]!, a[2]), r[a[1]]); break;
                case HlOpcodeKind.Call0: case HlOpcodeKind.Call1: case HlOpcodeKind.Call2: case HlOpcodeKind.Call3: case HlOpcodeKind.Call4:
                    Put(Call(a[1], Args(2))); break;
                case HlOpcodeKind.CallN: Put(Call(a[1], Args(3))); break;
                case HlOpcodeKind.CallMethod: Put(Dispatch(r[a[3]] ?? throw new NullAccess($"in {NameOf(function.FunctionIndex)}:{pc}"), a[1], Args(3))); break;
                case HlOpcodeKind.CallThis: Put(Dispatch(r[0], a[1], Args(3).Prepend(r[0]).ToArray())); break;
                case HlOpcodeKind.CallClosure: Put(Invoke(r[a[1]], Args(3))); break;
                case HlOpcodeKind.Ret: return r[d];
                case HlOpcodeKind.Throw: throw new InvalidOperationException($"thrown in {NameOf(function.FunctionIndex)}:{pc}: {r[d]}");
                default: throw new NotSupportedException($"{op.Kind} in {NameOf(function.FunctionIndex)}:{pc}");
            }
        }
        throw new InvalidOperationException("no end of " + NameOf(function.FunctionIndex));
    }

    private static int Found(object self, int proto)
    {
        for (var at = Class(TypeOf(self)); at != null; at = (at.Super?.Value as HlTypeWithObj)?.Obj)
            foreach (var row in at.Protos)
                if (row.PIndex == proto) return row.FIndex;
        throw new MissingMethodException(TypeOf(self), "#" + proto);
    }
    private static HlEnumConstruct Constructor(HlType type, int index) => ((HlTypeWithEnum)type).Enum.Constructs[index];
    // A null in a register of a number is its zero.
    private static object? Fit(HlType type, object? value) => type.Kind switch
    {
        HlTypeKind.F32 or HlTypeKind.F64 => value == null ? 0d : Convert.ToDouble(value),
        HlTypeKind.I32 or HlTypeKind.UI8 or HlTypeKind.UI16 or HlTypeKind.I64 => value == null ? 0 : Convert.ToInt32(value),
        HlTypeKind.Bool => value ?? false,
        _ => value
    };
    private static bool Same(object? x, object? y) => x is int or double && y is int or double ? Convert.ToDouble(x) == Convert.ToDouble(y) :
        x is string or bool ? x.Equals(y) : ReferenceEquals(x, y);
    private static object? Global(int index)
    {
        if (globals.TryGetValue(index, out var value)) return value;
        var type = code.Globals[index].Value;
        return globals[index] = type is HlTypeWithObj { Obj: { } obj } ? New(obj.Name) : new Value { Index = -1 };
    }
    public static object? GlobalAt(int index) => Global(index);
    public static object? Argument(int function, int index) => Inertly(code.GetFunctionById(function).LocalVariables[index].Value);
    public static void SetGlobal(string type, object value) => globals[Enumerable.Range(0, code.Globals.Count)
        .First(i => code.Globals[i].Value is HlTypeWithObj { Obj: { } obj } && obj.Name == type)] = value;
}
