// Gate G11 helper (migration design section 3, G11 row; batch B2c): read-only metadata reads for the contract-literal rule.
// System.Reflection.Metadata only; no code of the inspected assembly is loaded or run. Also used by
// build/gates/New-ContractLiterals.ps1 (the one-time generator of build/contract-literals.txt) on the Alpha2 binaries.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace TwinCells.Gates
{
    public static class G11Meta
    {
        static readonly Dictionary<short, OpCode> Ops = new Dictionary<short, OpCode>();

        static G11Meta()
        {
            foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var op = (OpCode)f.GetValue(null)!;
                Ops[op.Value] = op;
            }
        }

        /// <summary>The type name as ILTool prints it: namespace.Name, nested types as Outer/Inner.</summary>
        public static string TypeName(MetadataReader r, TypeDefinitionHandle h)
        {
            var t = r.GetTypeDefinition(h);
            var dt = t.GetDeclaringType();
            if (!dt.IsNil) return TypeName(r, dt) + "/" + r.GetString(t.Name);
            var ns = r.GetString(t.Namespace);
            return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
        }

        /// <summary>Every string of the #US heap (the operands of ldstr), in heap order.</summary>
        public static string[] UserStrings(string dll)
        {
            var list = new List<string>();
            using var fs = File.OpenRead(dll);
            using var pe = new PEReader(fs);
            var md = pe.GetMetadataReader();
            if (md.GetHeapSize(HeapIndex.UserString) <= 1) return list.ToArray();
            var h = MetadataTokens.UserStringHandle(1);
            while (!h.IsNil)
            {
                list.Add(md.GetUserString(h));
                h = md.GetNextHandle(h);
            }
            return list.ToArray();
        }

        /// <summary>One line "type&lt;TAB&gt;string" per distinct (declaring type, ldstr operand) pair of every method body;
        /// type = the ILTool name of the method's declaring type (nested types with '/'). Strings are returned as they are
        /// (a TAB or a line break inside a string stays in the line; callers split at the first TAB only).</summary>
        public static string[] LdstrByType(string dll)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>();
            using var fs = File.OpenRead(dll);
            using var pe = new PEReader(fs);
            var md = pe.GetMetadataReader();
            foreach (var th in md.TypeDefinitions)
            {
                string tn = TypeName(md, th);
                foreach (var mh in md.GetTypeDefinition(th).GetMethods())
                {
                    var m = md.GetMethodDefinition(mh);
                    if (m.RelativeVirtualAddress == 0) continue;
                    var il = pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes();
                    if (il == null) continue;
                    foreach (var s in Strings(md, il))
                    {
                        var line = tn + "\t" + s;
                        if (seen.Add(line)) list.Add(line);
                    }
                }
            }
            return list.ToArray();
        }

        static IEnumerable<string> Strings(MetadataReader md, byte[] il)
        {
            int i = 0;
            while (i < il.Length)
            {
                short v = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
                i += il[i] == 0xFE ? 2 : 1;
                if (!Ops.TryGetValue(v, out var op)) throw new BadImageFormatException("unknown opcode 0x" + v.ToString("X4"));
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: i += 1; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8: case OperandType.InlineR: i += 8; break;
                    case OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; break; }
                    case OperandType.InlineString:
                        yield return md.GetUserString(MetadataTokens.UserStringHandle(BitConverter.ToInt32(il, i) & 0xFFFFFF));
                        i += 4;
                        break;
                    default: i += 4; break;
                }
            }
        }
    }
}
