// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G8, build-time half: lists every GameProxy type, method and field a compiled assembly references, in the line
// format of src/Startup/ProxyMemberCheck.cs (which checks the same lines by reflection at start-up). Read-only metadata
// walk with System.Reflection.Metadata; nothing from the inspected assembly is loaded for execution.
// Used by build/build.ps1 (list generation and check) and build/gates/G8.ps1.
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

public static class ProxyRefs
{
    sealed class Sig : ISignatureTypeProvider<string, object?>
    {
        readonly MetadataReader md;
        public Sig(MetadataReader md) { this.md = md; }
        public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
        public string GetByReferenceType(string e) => e + "&";
        public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
        public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
        public string GetGenericMethodParameter(object? c, int i) => "!!" + i;
        public string GetGenericTypeParameter(object? c, int i) => "!" + i;
        public string GetModifiedType(string m, string u, bool r) => u;
        public string GetPinnedType(string e) => e;
        public string GetPointerType(string e) => e + "*";
        public string GetPrimitiveType(PrimitiveTypeCode t) => "System." + t.ToString();
        public string GetSZArrayType(string e) => e + "[]";
        public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => DefName(r, h);
        public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => RefName(r, h);
        public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);
    }

    static string DefName(MetadataReader r, TypeDefinitionHandle h)
    {
        var t = r.GetTypeDefinition(h);
        var dt = t.GetDeclaringType();
        if (!dt.IsNil) return DefName(r, dt) + "/" + r.GetString(t.Name);
        var ns = r.GetString(t.Namespace);
        return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
    }

    static string RefName(MetadataReader r, TypeReferenceHandle h)
    {
        var t = r.GetTypeReference(h);
        if (t.ResolutionScope.Kind == HandleKind.TypeReference) return RefName(r, (TypeReferenceHandle)t.ResolutionScope) + "/" + r.GetString(t.Name);
        var ns = r.GetString(t.Namespace);
        return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
    }

    // The assembly a TypeRef finally resolves to (nested refs walk up to their outermost type).
    static string? RefAssembly(MetadataReader r, TypeReferenceHandle h)
    {
        var t = r.GetTypeReference(h);
        var scope = t.ResolutionScope;
        if (scope.Kind == HandleKind.TypeReference) return RefAssembly(r, (TypeReferenceHandle)scope);
        if (scope.Kind == HandleKind.AssemblyReference) return r.GetString(r.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
        return null;
    }

    // The GameProxy TypeRef behind a member's parent: a TypeRef itself, or the generic type of a GenericInst TypeSpec.
    static TypeReferenceHandle? ParentRef(MetadataReader r, EntityHandle parent)
    {
        if (parent.Kind == HandleKind.TypeReference) return (TypeReferenceHandle)parent;
        if (parent.Kind != HandleKind.TypeSpecification) return null;
        var blob = r.GetBlobReader(r.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
        blob.ReadSignatureTypeCode();                // CLASS or VALUETYPE
        var handle = blob.ReadTypeHandle();
        return handle.Kind == HandleKind.TypeReference ? (TypeReferenceHandle)handle : (TypeReferenceHandle?)null;
    }

    /// <summary>The sorted, distinct member lines of every reference into the assembly named <paramref name="target"/>.</summary>
    public static string[] Extract(string dllPath, string target) => Extract(File.ReadAllBytes(dllPath), target);

    public static string[] Extract(byte[] image, string target)
    {
        using var ms = new MemoryStream(image, false);
        using var pe = new PEReader(ms);
        var r = pe.GetMetadataReader();
        var sig = new Sig(r);
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var th in r.TypeReferences)
            if (RefAssembly(r, th) == target) lines.Add("T " + RefName(r, th));
        foreach (var mh in r.MemberReferences)
        {
            var m = r.GetMemberReference(mh);
            var parent = ParentRef(r, m.Parent);
            if (parent == null || RefAssembly(r, parent.Value) != target) continue;
            var owner = RefName(r, parent.Value);
            var name = r.GetString(m.Name);
            if (m.GetKind() == MemberReferenceKind.Method)
            {
                var s = m.DecodeMethodSignature(sig, null);
                lines.Add("M " + owner + "::" + name + "(" + string.Join(",", s.ParameterTypes) + ")" +
                          (s.GenericParameterCount > 0 ? "`" + s.GenericParameterCount : "") + ":" + s.ReturnType);
            }
            else
            {
                lines.Add("F " + owner + "::" + name + ":" + m.DecodeFieldSignature(sig, null));
            }
        }
        return lines.ToArray();
    }

    // ------------------------------------------------------------------------------------------------ M1 B3c: owners
    // The owner column of build/gameproxy-members.txt (migration design 1.7; src/Startup/ProxyMemberCheck.cs reads it): for
    // every line of Extract, the set of TwinCells types that reference the TypeRef or MemberRef behind it, mapped through
    // type-origin.tsv. A type references what its own metadata names (base type, interfaces, generic constraints, field,
    // method, property and event signatures, method bodies: IL tokens, locals, catch types; MethodImpls; custom attribute
    // constructors on it and its members), closed over the handles those name (a MemberRef its parent and signature, a
    // TypeSpec or MethodSpec its blob, a nested TypeRef its outer TypeRef, a StandAloneSig its blob). Assembly- and
    // module-level attributes count as core. A compiler-made type without a type-origin row takes the row of its nearest
    // declaring type; a top-level one (<Module>, <PrivateImplementationDetails>, anonymous types) is core. Owner of a line:
    // "core" when any referencing type is not of a parts/NN-X origin (or nothing references it: fail closed), otherwise the
    // module names X of the referencing parts, comma-separated in folder order.

    sealed class Collect : ISignatureTypeProvider<object?, object?>
    {
        public readonly List<EntityHandle> Handles = new List<EntityHandle>();
        public object? GetArrayType(object? e, ArrayShape s) => null;
        public object? GetByReferenceType(object? e) => null;
        public object? GetFunctionPointerType(MethodSignature<object?> s) => null;
        public object? GetGenericInstantiation(object? g, ImmutableArray<object?> a) => null;
        public object? GetGenericMethodParameter(object? c, int i) => null;
        public object? GetGenericTypeParameter(object? c, int i) => null;
        public object? GetModifiedType(object? m, object? u, bool r) => null;
        public object? GetPinnedType(object? e) => null;
        public object? GetPointerType(object? e) => null;
        public object? GetPrimitiveType(PrimitiveTypeCode t) => null;
        public object? GetSZArrayType(object? e) => null;
        public object? GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) { Handles.Add(h); return null; }
        public object? GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) { Handles.Add(h); return null; }
        public object? GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) { Handles.Add(h); return null; }
    }

    static Dictionary<short, System.Reflection.Emit.OperandType>? s_operands;

    static Dictionary<short, System.Reflection.Emit.OperandType> Operands()
    {
        if (s_operands != null) return s_operands;
        var d = new Dictionary<short, System.Reflection.Emit.OperandType>();
        foreach (var f in typeof(System.Reflection.Emit.OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            if (f.GetValue(null) is System.Reflection.Emit.OpCode op) d[op.Value] = op.OperandType;
        return s_operands = d;
    }

    // the metadata tokens an IL body names (field, method, type, token and signature operands)
    static void IlTokens(byte[] il, List<EntityHandle>? into, Action<int>? userString = null)
    {
        var ops = Operands();
        int i = 0;
        while (i < il.Length)
        {
            short code = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            if (!ops.TryGetValue(code, out var kind)) throw new BadImageFormatException("unknown IL opcode 0x" + ((ushort)code).ToString("X"));
            switch (kind)
            {
                case System.Reflection.Emit.OperandType.InlineNone: break;
                case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                case System.Reflection.Emit.OperandType.ShortInlineI:
                case System.Reflection.Emit.OperandType.ShortInlineVar: i += 1; break;
                case System.Reflection.Emit.OperandType.InlineVar: i += 2; break;
                case System.Reflection.Emit.OperandType.InlineI8:
                case System.Reflection.Emit.OperandType.InlineR: i += 8; break;
                case System.Reflection.Emit.OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; break; }
                case System.Reflection.Emit.OperandType.InlineField:
                case System.Reflection.Emit.OperandType.InlineMethod:
                case System.Reflection.Emit.OperandType.InlineTok:
                case System.Reflection.Emit.OperandType.InlineType:
                case System.Reflection.Emit.OperandType.InlineSig:
                    into?.Add(MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i))); i += 4; break;
                case System.Reflection.Emit.OperandType.InlineString:
                    userString?.Invoke(BitConverter.ToInt32(il, i) & 0xFFFFFF); i += 4; break;
                default: i += 4; break;   // InlineBrTarget, InlineI, ShortInlineR, InlineString
            }
        }
    }

    static void Attributes(MetadataReader r, CustomAttributeHandleCollection c, List<EntityHandle> into)
    {
        foreach (var h in c) into.Add(r.GetCustomAttribute(h).Constructor);
    }

    static void GenericParameters(MetadataReader r, GenericParameterHandleCollection c, List<EntityHandle> into)
    {
        foreach (var gh in c)
        {
            var gp = r.GetGenericParameter(gh);
            Attributes(r, gp.GetCustomAttributes(), into);
            foreach (var ch in gp.GetConstraints()) { var gc = r.GetGenericParameterConstraint(ch); into.Add(gc.Type); Attributes(r, gc.GetCustomAttributes(), into); }
        }
    }

    // the handles a type's own metadata names directly
    static List<EntityHandle> Direct(PEReader pe, MetadataReader r, TypeDefinition t)
    {
        var into = new List<EntityHandle>();
        var col = new Collect();
        if (!t.BaseType.IsNil) into.Add(t.BaseType);
        foreach (var ih in t.GetInterfaceImplementations()) { var ii = r.GetInterfaceImplementation(ih); into.Add(ii.Interface); Attributes(r, ii.GetCustomAttributes(), into); }
        GenericParameters(r, t.GetGenericParameters(), into);
        Attributes(r, t.GetCustomAttributes(), into);
        foreach (var fh in t.GetFields()) { var f = r.GetFieldDefinition(fh); f.DecodeSignature(col, null); Attributes(r, f.GetCustomAttributes(), into); }
        foreach (var mh in t.GetMethods())
        {
            var m = r.GetMethodDefinition(mh);
            m.DecodeSignature(col, null);
            Attributes(r, m.GetCustomAttributes(), into);
            GenericParameters(r, m.GetGenericParameters(), into);
            foreach (var ph in m.GetParameters()) Attributes(r, r.GetParameter(ph).GetCustomAttributes(), into);
            if (m.RelativeVirtualAddress == 0) continue;
            var body = pe.GetMethodBody(m.RelativeVirtualAddress);
            if (!body.LocalSignature.IsNil) into.Add(body.LocalSignature);
            foreach (var er in body.ExceptionRegions) if (!er.CatchType.IsNil) into.Add(er.CatchType);
            var il = body.GetILBytes();
            if (il != null) IlTokens(il, into);
        }
        foreach (var ph in t.GetProperties()) { var p = r.GetPropertyDefinition(ph); p.DecodeSignature(col, null); Attributes(r, p.GetCustomAttributes(), into); }
        foreach (var eh in t.GetEvents()) { var e = r.GetEventDefinition(eh); into.Add(e.Type); Attributes(r, e.GetCustomAttributes(), into); }
        foreach (var ih in t.GetMethodImplementations()) { var mi = r.GetMethodImplementation(ih); into.Add(mi.MethodBody); into.Add(mi.MethodDeclaration); }
        into.AddRange(col.Handles);
        return into;
    }

    // the closure of handles: what a TypeRef, TypeSpec, MemberRef, MethodSpec or StandAloneSig names in turn
    static HashSet<EntityHandle> Closure(MetadataReader r, List<EntityHandle> start)
    {
        var seen = new HashSet<EntityHandle>();
        var work = new Stack<EntityHandle>(start);
        var col = new Collect();
        while (work.Count > 0)
        {
            var h = work.Pop();
            if (h.IsNil || !seen.Add(h)) continue;
            col.Handles.Clear();
            switch (h.Kind)
            {
                case HandleKind.TypeReference:
                    { var tr = r.GetTypeReference((TypeReferenceHandle)h); if (tr.ResolutionScope.Kind == HandleKind.TypeReference) work.Push((TypeReferenceHandle)tr.ResolutionScope); break; }
                case HandleKind.TypeSpecification:
                    r.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(col, null); break;
                case HandleKind.MemberReference:
                    {
                        var m = r.GetMemberReference((MemberReferenceHandle)h);
                        work.Push(m.Parent);
                        if (m.GetKind() == MemberReferenceKind.Method) m.DecodeMethodSignature(col, null); else m.DecodeFieldSignature(col, null);
                        break;
                    }
                case HandleKind.MethodSpecification:
                    { var ms = r.GetMethodSpecification((MethodSpecificationHandle)h); work.Push(ms.Method); ms.DecodeSignature(col, null); break; }
                case HandleKind.StandaloneSignature:
                    {
                        var ss = r.GetStandaloneSignature((StandaloneSignatureHandle)h);
                        if (ss.GetKind() == StandaloneSignatureKind.LocalVariables) ss.DecodeLocalSignature(col, null); else ss.DecodeMethodSignature(col, null);
                        break;
                    }
            }
            foreach (var x in col.Handles) work.Push(x);
        }
        return seen;
    }

    /// <summary>The module an origin of type-origin.tsv belongs to ("parts/NN-X" -> X), or null for core.</summary>
    public static string? ModuleOfOrigin(string? origin)
    {
        if (origin == null || !origin.StartsWith("parts/", StringComparison.Ordinal) || origin.Contains("+")) return null;
        var folder = origin.Substring(6);
        return folder.Length > 3 && char.IsDigit(folder[0]) && char.IsDigit(folder[1]) && folder[2] == '-' ? folder.Substring(3) : null;
    }

    static string? OriginOf(IReadOnlyDictionary<string, string> origins, string typeName)
    {
        var x = typeName;
        while (true)
        {
            if (origins.TryGetValue(x, out var o)) return o;
            int i = x.LastIndexOf('/');
            if (i < 0) return null;
            x = x.Substring(0, i);
        }
    }

    /// <summary>Extract's lines, each with its owner column (TAB, then "core" or the comma-separated module names in
    /// folder order). <paramref name="origins"/>: type-origin.tsv (type -> origin) of the build that made the image.</summary>
    public static string[] ExtractOwned(byte[] image, string target, IReadOnlyDictionary<string, string> origins)
    {
        using var ms = new MemoryStream(image, false);
        using var pe = new PEReader(ms);
        var r = pe.GetMetadataReader();
        var sig = new Sig(r);
        var lineOf = new Dictionary<EntityHandle, string>();
        foreach (var th in r.TypeReferences)
            if (RefAssembly(r, th) == target) lineOf[th] = "T " + RefName(r, th);
        foreach (var mh in r.MemberReferences)
        {
            var m = r.GetMemberReference(mh);
            var parent = ParentRef(r, m.Parent);
            if (parent == null || RefAssembly(r, parent.Value) != target) continue;
            var owner = RefName(r, parent.Value);
            var name = r.GetString(m.Name);
            if (m.GetKind() == MemberReferenceKind.Method)
            {
                var s = m.DecodeMethodSignature(sig, null);
                lineOf[mh] = "M " + owner + "::" + name + "(" + string.Join(",", s.ParameterTypes) + ")" + (s.GenericParameterCount > 0 ? "`" + s.GenericParameterCount : "") + ":" + s.ReturnType;
            }
            else lineOf[mh] = "F " + owner + "::" + name + ":" + m.DecodeFieldSignature(sig, null);
        }
        // line -> its users (core, or a module name with its folder number for the order)
        var users = new Dictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var l in lineOf.Values) if (!users.ContainsKey(l)) users[l] = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Mark(IEnumerable<EntityHandle> closure, string key, string ownerName)
        {
            foreach (var h in closure) if (lineOf.TryGetValue(h, out var l)) users[l][key] = ownerName;
        }
        foreach (var th in r.TypeDefinitions)
        {
            var t = r.GetTypeDefinition(th);
            var origin = OriginOf(origins, DefName(r, th));
            bool loot = origin == "src" && DefName(r, th).StartsWith("TwinCells.Modes.SharedLoot.", StringComparison.Ordinal);
            var module = loot ? "SharedLoot" : ModuleOfOrigin(origin);
            var key = loot ? "mode/SharedLoot" : module == null ? "" : origin!.Substring(6);   // "NN-X": sorts in folder order; "" = core
            Mark(Closure(r, Direct(pe, r, t)), key, module ?? CoreName);
        }
        var level = new List<EntityHandle>();
        Attributes(r, r.GetAssemblyDefinition().GetCustomAttributes(), level);
        Attributes(r, r.GetModuleDefinition().GetCustomAttributes(), level);
        Mark(Closure(r, level), "", CoreName);
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var kv in users)
        {
            var u = kv.Value;
            string owner = u.Count == 0 || u.ContainsKey("") ? CoreName : string.Join(",", u.Values);
            lines.Add(kv.Key + "\t" + owner);
        }
        return lines.ToArray();
    }

    public const string CoreName = "core";

    /// <summary>The names of the assemblies an assembly references (gate G6).</summary>
    public static string[] AssemblyRefs(string dllPath)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader();
        return r.AssemblyReferences.Select(h => r.GetString(r.GetAssemblyReference(h).Name)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The bytes of a manifest resource, or null (gate G8: the embedded member list).</summary>
    public static byte[]? Resource(string dllPath, string name)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader();
        foreach (var h in r.ManifestResources)
        {
            var res = r.GetManifestResource(h);
            if (r.GetString(res.Name) != name || !res.Implementation.IsNil) continue;
            var dir = pe.PEHeaders.CorHeader!.ResourcesDirectory;
            if (!pe.PEHeaders.TryGetDirectoryOffset(dir, out var start)) return null;
            var all = pe.GetEntireImage().GetContent();
            int at = start + (int)res.Offset;
            int len = all[at] | (all[at + 1] << 8) | (all[at + 2] << 16) | (all[at + 3] << 24);
            var bytes = new byte[len];
            for (int i = 0; i < len; i++) bytes[i] = all[at + 4 + i];
            return bytes;
        }
        return null;
    }

    /// <summary>Every string of the #US heap (literals used by IL), in heap order (gate G6).</summary>
    // FL-1 may recognize three diagnostic notices on receive. A load of the same literal in
    // a producer (including a shared #US token) must still fail the protocol schema lock.
    public static string[] ExclusiveUserStrings(string path, string owner, string method, string[] allowed)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var names = new HashSet<string>(allowed, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var elsewhere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in reader.MethodDefinitions)
        {
            var definition = reader.GetMethodDefinition(handle);
            if (definition.RelativeVirtualAddress == 0) continue;
            var type = reader.GetTypeDefinition(definition.GetDeclaringType());
            bool receiver = type.Namespace.IsNil && reader.GetString(type.Name) == owner && reader.GetString(definition.Name) == method;
            var uses = receiver ? seen : elsewhere;
            IlTokens(pe.GetMethodBody(definition.RelativeVirtualAddress).GetILBytes()!, null, offset =>
            {
                string literal = reader.GetUserString(MetadataTokens.UserStringHandle(offset));
                if (names.Contains(literal)) uses.Add(literal);
            });
        }
        seen.ExceptWith(elsewhere);
        return seen.ToArray();
    }

    public static string[] UserStrings(string dllPath)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader();
        var list = new List<string>();
        var h = MetadataTokens.UserStringHandle(1);
        int size = r.GetHeapSize(HeapIndex.UserString);
        while (!h.IsNil && MetadataTokens.GetHeapOffset(h) < size)
        {
            list.Add(r.GetUserString(h));
            h = r.GetNextHandle(h);
        }
        return list.ToArray();
    }

    /// <summary>Names of the member references an assembly makes (gate G6: no GetILAsByteArray).</summary>
    public static string[] MemberRefNames(string dllPath)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader();
        return r.MemberReferences.Select(h => r.GetString(r.GetMemberReference(h).Name)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Custom attribute blobs (UTF-8 SerStrings) that contain <paramref name="needle"/> other than as a namespace prefix
    /// ("needle." followed by a type name, as typeof() arguments are encoded). Gate G6.
    /// </summary>
    public static string[] AttributeBlobsContaining(string dllPath, string needle)
    {
        using var fs = File.OpenRead(dllPath);
        using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader();
        var hits = new List<string>();
        foreach (var h in r.CustomAttributes)
        {
            var ca = r.GetCustomAttribute(h);
            var text = System.Text.Encoding.UTF8.GetString(r.GetBlobBytes(ca.Value));
            int at = 0;
            while ((at = text.IndexOf(needle, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = at + needle.Length;
                bool namespacePrefix = end < text.Length && text[end] == '.' && end + 1 < text.Length && char.IsLetter(text[end + 1]) &&
                                       !text.Substring(end).StartsWith(".MultiplayerSettings", StringComparison.Ordinal) &&
                                       !text.Substring(end).StartsWith(".AutoStart", StringComparison.Ordinal) &&
                                       !text.Substring(end).StartsWith(".ProtocolReplay", StringComparison.Ordinal);
                if (!namespacePrefix)
                    hits.Add("attribute 0x" + MetadataTokens.GetToken(h).ToString("X8") + ": " + text.Substring(Math.Max(0, at - 8), Math.Min(text.Length - Math.Max(0, at - 8), needle.Length + 40)).Replace('\0', ' '));
                at = end;
            }
        }
        return hits.ToArray();
    }
}