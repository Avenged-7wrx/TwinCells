// Used by build/gates/G-IL.ps1. Copied unchanged in logic from the fork-baseline audit tool (work/ILTool.cs).
// Read-only metadata/IL lister (System.Reflection.Metadata; no code from the inspected assembly is loaded or run).
// For every method with a body: declaring type full name (nested as Outer/Inner), name, decoded signature, IL size and a
// SHA-256 of the token-independent IL text (opcodes + resolved operand names/literals, branch targets as offsets).
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

public sealed class ILToolSig : ISignatureTypeProvider<string, object?>
{
    private readonly MetadataReader md;
    private readonly bool keepModifiers;
    // keepModifiers: also print modreq/modopt (volatile, init-only setters, in parameters); used by the metadata section
    // only, so the member keys and IL text stay exactly as before.
    public ILToolSig(MetadataReader md, bool keepModifiers = false) { this.md = md; this.keepModifiers = keepModifiers; }
    public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
    public string GetByReferenceType(string e) => e + "&";
    public string GetFunctionPointerType(MethodSignature<string> s) => keepModifiers ? "fnptr(" + s.Header.RawValue.ToString("X2") + ":" + s.ReturnType + "(" + string.Join(",", s.ParameterTypes) + "))" : "fnptr";
    public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
    public string GetGenericMethodParameter(object? c, int i) => "!!" + i;
    public string GetGenericTypeParameter(object? c, int i) => "!" + i;
    public string GetModifiedType(string m, string u, bool r) => keepModifiers ? u + (r ? " modreq(" : " modopt(") + m + ")" : u;
    public string GetPinnedType(string e) => e + " pinned";
    public string GetPointerType(string e) => e + "*";
    public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString();
    public string GetSZArrayType(string e) => e + "[]";
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => ILTool.TypeName(r, h);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => ILTool.TypeRefName(r, h);
    public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);
}

public static class ILTool
{
    static readonly Dictionary<short, OpCode> Ops = new();
    static ILTool()
    {
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        { var op = (OpCode)f.GetValue(null)!; Ops[op.Value] = op; }
    }
    public static string TypeName(MetadataReader r, TypeDefinitionHandle h)
    {
        var t = r.GetTypeDefinition(h);
        var dt = t.GetDeclaringType();
        if (!dt.IsNil) return TypeName(r, dt) + "/" + r.GetString(t.Name);
        var ns = r.GetString(t.Namespace);
        return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
    }
    public static string TypeRefName(MetadataReader r, TypeReferenceHandle h)
    {
        var t = r.GetTypeReference(h);
        if (t.ResolutionScope.Kind == HandleKind.TypeReference) return TypeRefName(r, (TypeReferenceHandle)t.ResolutionScope) + "/" + r.GetString(t.Name);
        var ns = r.GetString(t.Namespace);
        return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
    }
    static string Sig(MetadataReader r, MethodSignature<string> s) => s.ReturnType + "(" + string.Join(",", s.ParameterTypes) + ")" + (s.GenericParameterCount > 0 ? "`" + s.GenericParameterCount : "");
    static string MethodDefName(MetadataReader r, ILToolSig p, MethodDefinitionHandle h)
    {
        var m = r.GetMethodDefinition(h);
        return TypeName(r, m.GetDeclaringType()) + "::" + r.GetString(m.Name) + "|" + Sig(r, m.DecodeSignature(p, null));
    }
    static string ParentName(MetadataReader r, ILToolSig p, EntityHandle h)
    {
        switch (h.Kind)
        {
            case HandleKind.TypeReference: return TypeRefName(r, (TypeReferenceHandle)h);
            case HandleKind.TypeDefinition: return TypeName(r, (TypeDefinitionHandle)h);
            case HandleKind.TypeSpecification: return r.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(p, null);
            case HandleKind.MethodDefinition: return MethodDefName(r, p, (MethodDefinitionHandle)h);
            default: return h.Kind.ToString();
        }
    }
    public static string Token(MetadataReader r, ILToolSig p, int token)
    {
        var h = MetadataTokens.EntityHandle(token);
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition: return MethodDefName(r, p, (MethodDefinitionHandle)h);
            case HandleKind.FieldDefinition:
                { var f = r.GetFieldDefinition((FieldDefinitionHandle)h); return TypeName(r, f.GetDeclaringType()) + "::" + r.GetString(f.Name) + ":" + f.DecodeSignature(p, null); }
            case HandleKind.MemberReference:
                {
                    var m = r.GetMemberReference((MemberReferenceHandle)h);
                    string sig = m.GetKind() == MemberReferenceKind.Method ? Sig(r, m.DecodeMethodSignature(p, null)) : ":" + m.DecodeFieldSignature(p, null);
                    return ParentName(r, p, m.Parent) + "::" + r.GetString(m.Name) + "|" + sig;
                }
            case HandleKind.MethodSpecification:
                { var s = r.GetMethodSpecification((MethodSpecificationHandle)h); return Token(r, p, MetadataTokens.GetToken(s.Method)) + "<" + string.Join(",", s.DecodeSignature(p, null)) + ">"; }
            case HandleKind.TypeDefinition: case HandleKind.TypeReference: case HandleKind.TypeSpecification: return ParentName(r, p, h);
            case HandleKind.StandaloneSignature: return "sig";
            default: return h.Kind.ToString();
        }
    }
    public static List<string> Disasm(MetadataReader r, ILToolSig p, byte[] il)
    {
        var lines = new List<string>(); int i = 0;
        while (i < il.Length)
        {
            int start = i; short v = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            var op = Ops[v]; string operand = "";
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: operand = "IL_" + (i + 1 + (sbyte)il[i]).ToString("x4"); i += 1; break;
                case OperandType.InlineBrTarget: operand = "IL_" + (i + 4 + BitConverter.ToInt32(il, i)).ToString("x4"); i += 4; break;
                case OperandType.ShortInlineI: operand = ((sbyte)il[i]).ToString(); i += 1; break;
                case OperandType.ShortInlineVar: operand = il[i].ToString(); i += 1; break;
                case OperandType.InlineVar: operand = BitConverter.ToUInt16(il, i).ToString(); i += 2; break;
                case OperandType.InlineI: operand = BitConverter.ToInt32(il, i).ToString(); i += 4; break;
                case OperandType.InlineI8: operand = BitConverter.ToInt64(il, i).ToString(); i += 8; break;
                case OperandType.ShortInlineR: operand = BitConverter.ToSingle(il, i).ToString("R"); i += 4; break;
                case OperandType.InlineR: operand = BitConverter.ToDouble(il, i).ToString("R"); i += 8; break;
                case OperandType.InlineString: operand = "\"" + r.GetUserString(MetadataTokens.UserStringHandle(BitConverter.ToInt32(il, i) & 0xFFFFFF)).Replace("\n", "\\n").Replace("\r", "\\r") + "\""; i += 4; break;
                case OperandType.InlineSwitch:
                    { int n = BitConverter.ToInt32(il, i); i += 4; int bas = i + 4 * n; var t = new List<string>(); for (int k = 0; k < n; k++) { t.Add("IL_" + (bas + BitConverter.ToInt32(il, i)).ToString("x4")); i += 4; } operand = string.Join(",", t); break; }
                default: operand = Token(r, p, BitConverter.ToInt32(il, i)); i += 4; break;
            }
            lines.Add("IL_" + start.ToString("x4") + ": " + op.Name + (operand.Length > 0 ? " " + operand : ""));
        }
        return lines;
    }
    // Writes <out>.methods.tsv (type, member key, ilSize, hash) and <out>.il.txt (full normalized IL per method).
    public static int Dump(string dll, string outPrefix)
    {
        using var fs = File.OpenRead(dll); using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader(); var p = new ILToolSig(r);
        using var tsv = new StreamWriter(outPrefix + ".methods.tsv", false, new UTF8Encoding(false));
        using var ilw = new StreamWriter(outPrefix + ".il.txt", false, new UTF8Encoding(false));
        using var types = new StreamWriter(outPrefix + ".types.tsv", false, new UTF8Encoding(false));
        int count = 0;
        foreach (var th in r.TypeDefinitions)
        {
            var t = r.GetTypeDefinition(th); string tn = TypeName(r, th);
            types.WriteLine(tn + "\t" + t.Attributes + "\t" + t.GetFields().Count + "\t" + t.GetMethods().Count);
            foreach (var fh in t.GetFields()) { var f = r.GetFieldDefinition(fh); tsv.WriteLine("F\t" + tn + "\t" + r.GetString(f.Name) + ":" + f.DecodeSignature(p, null) + "\t" + f.Attributes + "\t-\t-"); }
            foreach (var mh in t.GetMethods())
            {
                var m = r.GetMethodDefinition(mh); string key = r.GetString(m.Name) + "|" + Sig(r, m.DecodeSignature(p, null));
                if (m.RelativeVirtualAddress == 0) { tsv.WriteLine("M\t" + tn + "\t" + key + "\t" + m.Attributes + "\t0\tnobody"); continue; }
                var body = pe.GetMethodBody(m.RelativeVirtualAddress); var il = body.GetILBytes()!;
                var lines = Disasm(r, p, il);
                foreach (var e in body.ExceptionRegions) lines.Add("eh " + e.Kind + " try=" + e.TryOffset + "+" + e.TryLength + " h=" + e.HandlerOffset + "+" + e.HandlerLength + (e.CatchType.IsNil ? "" : " " + ParentName(r, p, e.CatchType)));
                string text = string.Join("\n", lines);
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).Substring(0, 16);
                tsv.WriteLine("M\t" + tn + "\t" + key + "\t" + m.Attributes + "\t" + il.Length + "\t" + hash);
                ilw.WriteLine("== " + tn + "::" + key + "  il=" + il.Length + " hash=" + hash);
                foreach (var l in lines) ilw.WriteLine("   " + l);
                count++;
            }
        }
        return count;
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Metadata section (review R1-1). Writes <out>.meta.tsv: one line "KIND<TAB>key<TAB>value" per item, with the same
    // member keys as Dump, for everything that changes behaviour without changing an IL body:
    //   T    type: flags, base type, interfaces (with their attributes), layout, generic parameters, custom attributes,
    //        declarative security
    //   F    field: flags, signature with modifiers, constant, RVA data hash, explicit offset, marshalling, attributes
    //   M    method: flags, impl flags, signature with modifiers, P/Invoke map, parameters (flags, constants, marshalling,
    //        attributes), generic parameters, attributes, security, explicit overrides (MethodImpl rows), local variable
    //        types, max stack and InitLocals
    //   P/E  property / event: flags, signature or event type, accessors, constant, attributes
    //   ASM, MOD, AREF, MREF, RES, PE: assembly identity and attributes, module name and attributes, assembly and module
    //        references, manifest resources (with a content hash), PE/COR header flags
    // Custom attributes are decoded to text (constructor + fixed and named arguments); an undecodable blob is printed
    // byte for byte. Read-only, like Dump.
    public static int DumpMeta(string dll, string outPrefix)
    {
        using var fs = File.OpenRead(dll); using var pe = new PEReader(fs);
        var r = pe.GetMetadataReader(); var p = new ILToolSig(r); var pm = new ILToolSig(r, true);
        var ap = new ILToolAttrProvider(r);
        var lines = new List<string>();
        void Add(string kind, string key, string value) => lines.Add(kind + "\t" + Esc(key) + "\t" + Esc(value));

        // explicit overrides, keyed by the implementing method
        var overrides = new Dictionary<MethodDefinitionHandle, List<string>>();
        foreach (var th in r.TypeDefinitions)
            foreach (var ih in r.GetTypeDefinition(th).GetMethodImplementations())
            {
                var mi = r.GetMethodImplementation(ih);
                if (mi.MethodBody.Kind != HandleKind.MethodDefinition) { Add("MIMPL", TypeName(r, th), Token(r, p, MetadataTokens.GetToken(mi.MethodBody)) + " => " + Token(r, p, MetadataTokens.GetToken(mi.MethodDeclaration))); continue; }
                var body = (MethodDefinitionHandle)mi.MethodBody;
                if (!overrides.TryGetValue(body, out var l)) overrides[body] = l = new List<string>();
                l.Add(Token(r, p, MetadataTokens.GetToken(mi.MethodDeclaration)));
            }
        var layoutSize = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var th in r.TypeDefinitions) { var lay = r.GetTypeDefinition(th).GetLayout(); if (!lay.IsDefault && lay.Size > 0) layoutSize[TypeName(r, th)] = lay.Size; }

        foreach (var th in r.TypeDefinitions)
        {
            var t = r.GetTypeDefinition(th); string tn = TypeName(r, th);
            var ifaces = new List<string>();
            foreach (var ih in t.GetInterfaceImplementations())
            {
                var ii = r.GetInterfaceImplementation(ih);
                var a = Attrs(r, p, ap, ii.GetCustomAttributes());
                ifaces.Add(ParentName(r, p, ii.Interface) + (a.Length > 0 ? "{" + a + "}" : ""));
            }
            ifaces.Sort(StringComparer.Ordinal);
            var layout = t.GetLayout();
            Add("T", tn, "flags=" + t.Attributes + ";base=" + (t.BaseType.IsNil ? "-" : ParentName(r, p, t.BaseType)) + ";ifaces=[" + string.Join(",", ifaces) + "]" +
                (layout.IsDefault ? "" : ";layout=" + layout.PackingSize + "/" + layout.Size) + GenericParams(r, p, ap, t.GetGenericParameters()) +
                ";attrs=[" + Attrs(r, p, ap, t.GetCustomAttributes()) + "]" + Security(r, t.GetDeclarativeSecurityAttributes()));

            foreach (var fh in t.GetFields())
            {
                var f = r.GetFieldDefinition(fh);
                string key = tn + "::" + r.GetString(f.Name) + ":" + f.DecodeSignature(p, null);
                var sb = new StringBuilder("flags=" + f.Attributes + ";sig=" + f.DecodeSignature(pm, null));
                if (!f.GetDefaultValue().IsNil) sb.Append(";const=" + Constant(r, f.GetDefaultValue()));
                int rva = f.GetRelativeVirtualAddress();
                if (rva != 0)
                {
                    var ftype = f.DecodeSignature(p, null);
                    int size = layoutSize.TryGetValue(ftype, out var s) ? s : PrimitiveSize(ftype);
                    var data = pe.GetSectionData(rva);
                    if (size > 0 && data.Length >= size) { var bytes = data.GetContent(0, size).ToArray(); sb.Append(";rva=" + size + ":" + Hash16(bytes)); }
                    else sb.Append(";rva=unknown-size");
                }
                if (f.GetOffset() >= 0) sb.Append(";offset=" + f.GetOffset());
                if (!f.GetMarshallingDescriptor().IsNil) sb.Append(";marshal=" + Convert.ToHexString(r.GetBlobBytes(f.GetMarshallingDescriptor())));
                sb.Append(";attrs=[" + Attrs(r, p, ap, f.GetCustomAttributes()) + "]");
                Add("F", key, sb.ToString());
            }

            foreach (var mh in t.GetMethods())
            {
                var m = r.GetMethodDefinition(mh);
                string key = tn + "::" + r.GetString(m.Name) + "|" + Sig(r, m.DecodeSignature(p, null));
                var ms = m.DecodeSignature(pm, null);
                var sb = new StringBuilder("flags=" + m.Attributes + ";impl=" + m.ImplAttributes + ";sig=" + ms.Header.RawValue.ToString("X2") + ":" + ms.ReturnType + "(" + string.Join(",", ms.ParameterTypes) + ")");
                var imp = m.GetImport();
                if (!imp.Module.IsNil) sb.Append(";pinvoke=" + r.GetString(r.GetModuleReference(imp.Module).Name) + "!" + r.GetString(imp.Name) + "/" + imp.Attributes);
                sb.Append(GenericParams(r, p, ap, m.GetGenericParameters()));
                var ps = new List<string>();
                foreach (var ph in m.GetParameters())
                {
                    var pa = r.GetParameter(ph);
                    var s = pa.SequenceNumber + ":" + r.GetString(pa.Name) + ":" + pa.Attributes;
                    if (!pa.GetDefaultValue().IsNil) s += ":const=" + Constant(r, pa.GetDefaultValue());
                    if (!pa.GetMarshallingDescriptor().IsNil) s += ":marshal=" + Convert.ToHexString(r.GetBlobBytes(pa.GetMarshallingDescriptor()));
                    var a = Attrs(r, p, ap, pa.GetCustomAttributes());
                    if (a.Length > 0) s += ":attrs=" + a;
                    ps.Add(s);
                }
                sb.Append(";params=[" + string.Join(",", ps) + "]");
                sb.Append(";attrs=[" + Attrs(r, p, ap, m.GetCustomAttributes()) + "]" + Security(r, m.GetDeclarativeSecurityAttributes()));
                if (overrides.TryGetValue(mh, out var ov)) { ov.Sort(StringComparer.Ordinal); sb.Append(";overrides=[" + string.Join(",", ov) + "]"); }
                if (m.RelativeVirtualAddress != 0)
                {
                    var body = pe.GetMethodBody(m.RelativeVirtualAddress);
                    sb.Append(";maxstack=" + body.MaxStack + ";initlocals=" + body.LocalVariablesInitialized);
                    if (!body.LocalSignature.IsNil)
                        sb.Append(";locals=[" + string.Join(",", r.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(pm, null)) + "]");
                }
                Add("M", key, sb.ToString());
            }

            foreach (var ph in t.GetProperties())
            {
                var pd = r.GetPropertyDefinition(ph);
                var sig = pd.DecodeSignature(pm, null);
                var acc = pd.GetAccessors();
                var others = acc.Others.Select(o => MethodShort(r, p, o)).OrderBy(x => x, StringComparer.Ordinal);
                Add("P", tn + "::" + r.GetString(pd.Name) + ":" + sig.ReturnType + "(" + string.Join(",", sig.ParameterTypes) + ")",
                    "flags=" + pd.Attributes + ";get=" + MethodShort(r, p, acc.Getter) + ";set=" + MethodShort(r, p, acc.Setter) + ";others=[" + string.Join(",", others) + "]" +
                    (pd.GetDefaultValue().IsNil ? "" : ";const=" + Constant(r, pd.GetDefaultValue())) + ";attrs=[" + Attrs(r, p, ap, pd.GetCustomAttributes()) + "]");
            }
            foreach (var eh in t.GetEvents())
            {
                var ed = r.GetEventDefinition(eh);
                var acc = ed.GetAccessors();
                var others = acc.Others.Select(o => MethodShort(r, p, o)).OrderBy(x => x, StringComparer.Ordinal);
                Add("E", tn + "::" + r.GetString(ed.Name),
                    "flags=" + ed.Attributes + ";type=" + ParentName(r, p, ed.Type) + ";add=" + MethodShort(r, p, acc.Adder) + ";remove=" + MethodShort(r, p, acc.Remover) +
                    ";raise=" + MethodShort(r, p, acc.Raiser) + ";others=[" + string.Join(",", others) + "];attrs=[" + Attrs(r, p, ap, ed.GetCustomAttributes()) + "]");
            }
        }

        var asm = r.GetAssemblyDefinition();
        Add("ASM", "assembly", "name=" + r.GetString(asm.Name) + ";version=" + asm.Version + ";culture=" + r.GetString(asm.Culture) + ";flags=" + asm.Flags +
            ";hash=" + asm.HashAlgorithm + ";publickey=" + (asm.PublicKey.IsNil ? "-" : Hash16(r.GetBlobBytes(asm.PublicKey))) +
            ";attrs=[" + Attrs(r, p, ap, asm.GetCustomAttributes()) + "]" + Security(r, asm.GetDeclarativeSecurityAttributes()));
        var mod = r.GetModuleDefinition();
        Add("MOD", "module", "name=" + r.GetString(mod.Name) + ";generation=" + mod.Generation + ";attrs=[" + Attrs(r, p, ap, mod.GetCustomAttributes()) + "]");
        foreach (var ah in r.AssemblyReferences)
        {
            var a = r.GetAssemblyReference(ah);
            Add("AREF", r.GetString(a.Name), "version=" + a.Version + ";culture=" + r.GetString(a.Culture) + ";flags=" + a.Flags +
                ";key=" + (a.PublicKeyOrToken.IsNil ? "-" : Convert.ToHexString(r.GetBlobBytes(a.PublicKeyOrToken))) + ";attrs=[" + Attrs(r, p, ap, a.GetCustomAttributes()) + "]");
        }
        for (int i = 1; i <= r.GetTableRowCount(TableIndex.ModuleRef); i++)
            Add("MREF", r.GetString(r.GetModuleReference(MetadataTokens.ModuleReferenceHandle(i)).Name), "-");
        var resDir = pe.PEHeaders.CorHeader!.ResourcesDirectory;
        foreach (var rh in r.ManifestResources)
        {
            var res = r.GetManifestResource(rh);
            string content = "-";
            if (res.Implementation.IsNil && resDir.Size > 0)
            {
                var data = pe.GetSectionData(resDir.RelativeVirtualAddress);
                var reader = data.GetReader((int)res.Offset, data.Length - (int)res.Offset);
                int len = reader.ReadInt32();
                content = len + ":" + Hash16(reader.ReadBytes(len));
            }
            else if (!res.Implementation.IsNil) content = "external:" + res.Implementation.Kind;
            Add("RES", r.GetString(res.Name), "flags=" + res.Attributes + ";content=" + content + ";attrs=[" + Attrs(r, p, ap, res.GetCustomAttributes()) + "]");
        }
        for (int i = 1; i <= r.GetTableRowCount(TableIndex.ExportedType); i++)
        {
            var x = r.GetExportedType(MetadataTokens.ExportedTypeHandle(i));
            Add("XTYPE", r.GetString(x.Namespace) + "." + r.GetString(x.Name), "flags=" + x.Attributes + ";impl=" + x.Implementation.Kind);
        }
        var cor = pe.PEHeaders.CorHeader!; var coff = pe.PEHeaders.CoffHeader; var opt = pe.PEHeaders.PEHeader!;
        Add("PE", "headers", "machine=" + coff.Machine + ";characteristics=" + coff.Characteristics + ";subsystem=" + opt.Subsystem +
            ";dllcharacteristics=" + opt.DllCharacteristics + ";corflags=" + cor.Flags + ";runtime=" + cor.MajorRuntimeVersion + "." + cor.MinorRuntimeVersion +
            ";entrypoint=" + (cor.EntryPointTokenOrRelativeVirtualAddress == 0 ? "-" : Token(r, p, cor.EntryPointTokenOrRelativeVirtualAddress)) +
            ";metadataversion=" + r.MetadataVersion);

        File.WriteAllLines(outPrefix + ".meta.tsv", lines, new UTF8Encoding(false));
        return lines.Count;
    }

    static string MethodShort(MetadataReader r, ILToolSig p, MethodDefinitionHandle h) =>
        h.IsNil ? "-" : r.GetString(r.GetMethodDefinition(h).Name) + "|" + Sig(r, r.GetMethodDefinition(h).DecodeSignature(p, null));

    static string GenericParams(MetadataReader r, ILToolSig p, ILToolAttrProvider ap, GenericParameterHandleCollection gps)
    {
        if (gps.Count == 0) return "";
        var list = new List<string>();
        foreach (var gh in gps)
        {
            var g = r.GetGenericParameter(gh);
            var cons = new List<string>();
            foreach (var ch in g.GetConstraints())
            {
                var c = r.GetGenericParameterConstraint(ch);
                var a = Attrs(r, p, ap, c.GetCustomAttributes());
                cons.Add(ParentName(r, p, c.Type) + (a.Length > 0 ? "{" + a + "}" : ""));
            }
            cons.Sort(StringComparer.Ordinal);
            list.Add(g.Index + ":" + r.GetString(g.Name) + ":" + g.Attributes + ":[" + string.Join(",", cons) + "]:attrs=[" + Attrs(r, p, ap, g.GetCustomAttributes()) + "]");
        }
        return ";generic=[" + string.Join(",", list) + "]";
    }

    static string Security(MetadataReader r, DeclarativeSecurityAttributeHandleCollection c)
    {
        if (c.Count == 0) return "";
        var list = new List<string>();
        foreach (var h in c) { var s = r.GetDeclarativeSecurityAttribute(h); list.Add(s.Action + ":" + Hash16(r.GetBlobBytes(s.PermissionSet))); }
        list.Sort(StringComparer.Ordinal);
        return ";security=[" + string.Join(",", list) + "]";
    }

    static string Attrs(MetadataReader r, ILToolSig p, ILToolAttrProvider ap, CustomAttributeHandleCollection c)
    {
        var list = new List<string>();
        foreach (var h in c)
        {
            var a = r.GetCustomAttribute(h);
            string ctor = Token(r, p, MetadataTokens.GetToken(a.Constructor));
            string args;
            try
            {
                var v = a.DecodeValue(ap);
                var parts = v.FixedArguments.Select(Arg).ToList();
                foreach (var n in v.NamedArguments) parts.Add(n.Kind + " " + n.Name + "=" + Arg(new CustomAttributeTypedArgument<string>(n.Type, n.Value)));
                args = string.Join(",", parts);
            }
            catch (Exception) { args = "raw:" + RawBlob(r.GetBlobBytes(a.Value)); }
            list.Add(ctor + "(" + args + ")");
        }
        list.Sort(StringComparer.Ordinal);
        return string.Join(";", list);
    }

    static string Arg(CustomAttributeTypedArgument<string> a)
    {
        if (a.Value is ImmutableArray<CustomAttributeTypedArgument<string>> arr) return a.Type + "{" + string.Join(",", arr.Select(Arg)) + "}";
        if (a.Value == null) return a.Type + ":null";
        if (a.Value is string s) return a.Type + ":\"" + s + "\"";
        if (a.Value is float f) return a.Type + ":" + f.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (a.Value is double d) return a.Type + ":" + d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (a.Value is IFormattable fm) return a.Type + ":" + fm.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
        return a.Type + ":" + a.Value;
    }

    static string Constant(MetadataReader r, ConstantHandle h)
    {
        var c = r.GetConstant(h);
        var br = r.GetBlobReader(c.Value);
        if (c.TypeCode == ConstantTypeCode.String) return "String:\"" + (br.Length == 0 ? "" : br.ReadUTF16(br.Length)) + "\"";
        if (c.TypeCode == ConstantTypeCode.NullReference) return "null";
        return c.TypeCode + ":" + Convert.ToHexString(r.GetBlobBytes(c.Value));
    }

    static int PrimitiveSize(string t) => t switch
    {
        "Boolean" or "Byte" or "SByte" => 1, "Char" or "Int16" or "UInt16" => 2, "Int32" or "UInt32" or "Single" => 4,
        "Int64" or "UInt64" or "Double" => 8, _ => 0,
    };

    static string RawBlob(byte[] b)
    {
        var sb = new StringBuilder();
        foreach (var x in b) { if (x >= 0x20 && x < 0x7F && x != (byte)'\\') sb.Append((char)x); else sb.Append("\\x" + x.ToString("X2")); }
        return sb.ToString();
    }

    public static string Hash16(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).Substring(0, 16);

    // Tabs and line breaks would break the TSV; other characters are kept.
    static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
}

// Custom attribute decoding: enum argument types defined in the inspected assembly are resolved from their value__
// field; a small table covers the BCL / Newtonsoft enums attributes use. Anything else makes DecodeValue throw, and the
// blob is then printed raw (still compared byte for byte).
public sealed class ILToolAttrProvider : ICustomAttributeTypeProvider<string>
{
    static readonly HashSet<string> KnownInt32Enums = new(StringComparer.Ordinal)
    {
        "System.AttributeTargets", "System.Diagnostics.DebuggableAttribute/DebuggingModes", "System.Runtime.InteropServices.LayoutKind",
        "System.Runtime.InteropServices.CharSet", "System.Runtime.InteropServices.CallingConvention", "System.Runtime.CompilerServices.MethodImplOptions",
        "System.ComponentModel.EditorBrowsableState", "System.Diagnostics.DebuggerBrowsableState", "System.Runtime.CompilerServices.LoadHint",
        "System.Security.Permissions.SecurityAction", "System.Runtime.InteropServices.ComInterfaceType", "System.Runtime.InteropServices.ClassInterfaceType",
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes", "System.Text.Json.Serialization.JsonIgnoreCondition",
        "Newtonsoft.Json.Required", "Newtonsoft.Json.NullValueHandling", "Newtonsoft.Json.DefaultValueHandling", "Newtonsoft.Json.ReferenceLoopHandling",
        "Newtonsoft.Json.ObjectCreationHandling", "Newtonsoft.Json.TypeNameHandling", "Newtonsoft.Json.MemberSerialization",
    };
    readonly Dictionary<string, PrimitiveTypeCode> localEnums = new(StringComparer.Ordinal);
    public ILToolAttrProvider(MetadataReader md)
    {
        var p = new ILToolSig(md);
        foreach (var th in md.TypeDefinitions)
            foreach (var fh in md.GetTypeDefinition(th).GetFields())
            {
                var f = md.GetFieldDefinition(fh);
                if ((f.Attributes & System.Reflection.FieldAttributes.Static) == 0 && md.GetString(f.Name) == "value__" &&
                    Enum.TryParse<PrimitiveTypeCode>(f.DecodeSignature(p, null), out var code))
                    localEnums[ILTool.TypeName(md, th)] = code;
            }
    }
    public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString();
    public string GetSystemType() => "System.Type";
    public string GetSZArrayType(string e) => e + "[]";
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => ILTool.TypeName(r, h);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => ILTool.TypeRefName(r, h);
    public string GetTypeFromSerializedName(string n) => n;
    public bool IsSystemType(string t) => t == "System.Type";
    public PrimitiveTypeCode GetUnderlyingEnumType(string type)
    {
        var n = type; int comma = n.IndexOf(','); if (comma >= 0) n = n.Substring(0, comma); n = n.Replace('+', '/').Trim();
        if (localEnums.TryGetValue(n, out var c)) return c;
        if (KnownInt32Enums.Contains(n)) return PrimitiveTypeCode.Int32;
        throw new BadImageFormatException("unknown enum type " + type);
    }
}
