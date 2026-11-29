// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G8 GameProxy check: every GameProxy type, method and field TwinCells.dll references must exist in the GameProxy
// the game loaded, with the same signature. The list is generated at build time from the compiled DLL's metadata
// (build/gates/ProxyRefs.cs, file build/gameproxy-members.txt, embedded as a resource) and checked here by reflection
// only: no IL is read, nothing is invoked. No game types are referenced, so tests/offline compiles this file and runs it
// against a GameProxy.dll.
//
// Line format (one per line, ordinal-sorted; '#' starts a comment):
//   T <type>[<TAB><owner>]
//   M <type>::<name>(<param>,...)[`<generic count>]:<return>[<TAB><owner>]
//   F <type>::<name>:<field type>[<TAB><owner>]
// <type> is "Namespace.Name", nested types "Outer/Inner", generic definitions keep their arity ("Name`1").
// Signature types: primitives and every other type by full name (System.Int32, dc.en.Hero), constructed generics
// "Name`1<arg,...>", class type parameters "!n", method type parameters "!!n", arrays "[]" / "[,]", by-ref "&",
// pointers "*", function pointers "fnptr". Custom modifiers are ignored on both sides.
// M1 B3c (migration design 1.7): the owner column, computed by build/build.ps1 from type-origin.tsv (build/gates/ProxyRefs.cs
// ExtractOwned): "core" when any type outside parts/ (legacy/, src/, build/generated, a compiler-made type without a
// part) references the member, otherwise the ModuleId names of the parts that reference it, comma-separated in table
// order. A missing core member blocks Twin Cells (M0); a member whose owners are only modules fails exactly those modules
// in ModuleHost's pre-pass (StartupGate passes them on). A line without an owner column is core (fail closed); an owner
// column that is empty or not "core" / identifiers is malformed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace TwinCells.Startup
{
    public static class ProxyMemberCheck
    {
        private const BindingFlags Declared =
            BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        /// <summary>The owner of members that core code (anything outside parts/) references.</summary>
        public const string CoreOwner = "core";

        public sealed class Result
        {
            public int Checked { get; internal set; }
            public int Types { get; internal set; }
            public int Methods { get; internal set; }
            public int Fields { get; internal set; }
            public List<string> Missing { get; } = new List<string>();
            public List<string> Malformed { get; } = new List<string>();
            public bool Ok => Checked > 0 && Missing.Count == 0 && Malformed.Count == 0;

            /// <summary>The missing members owned by core (a line without an owner column is core).</summary>
            public List<string> CoreMissing { get; } = new List<string>();

            /// <summary>Module name -> its missing members, for members whose owners are only modules (a member owned by
            /// two modules counts for both).</summary>
            public Dictionary<string, int> ModuleMissing { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

            /// <summary>Lines with an owner column ("core" or modules); the rest count as core.</summary>
            public int Owned { get; internal set; }

            /// <summary>Lines owned by modules only.</summary>
            public int ModuleOwned { get; internal set; }

            /// <summary>Twin Cells may start: the list is not empty, no core member is missing and no line is malformed
            /// (module-owned members may be missing: ModuleHost fails their modules).</summary>
            public bool CoreOk => Checked > 0 && CoreMissing.Count == 0 && Malformed.Count == 0;
        }

        /// <summary>Splits a member line into the member text and its owners (null = core, no owner column; an empty array =
        /// a malformed owner column).</summary>
        public static string Member(string line, out string[]? owners)
        {
            owners = null;
            int tab = line.IndexOf('\t');
            if (tab < 0)
                return line;
            var names = line.Substring(tab + 1).Split(',');
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool ok = true;
            foreach (var o in names)
                if (!IsOwnerName(o) || !seen.Add(o))
                    ok = false;
            if (seen.Contains(CoreOwner) && names.Length > 1)
                ok = false;   // "core" stands alone
            owners = ok ? names : Array.Empty<string>();
            return line.Substring(0, tab);
        }

        // an owner: "core" or a ModuleId name (ASCII letters and digits, a letter first)
        private static bool IsOwnerName(string s)
        {
            if (s.Length == 0 || !((s[0] >= 'A' && s[0] <= 'Z') || (s[0] >= 'a' && s[0] <= 'z')))
                return false;
            foreach (var c in s)
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                    return false;
            return true;
        }

        public static List<string> ReadLines(TextReader reader)
        {
            var lines = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                lines.Add(line);
            }

            return lines;
        }

        public static Result Check(Assembly proxy, IEnumerable<string> lines)
        {
            var result = new Result();
            var typeCache = new Dictionary<string, Type?>(StringComparer.Ordinal);
            var memberCache = new Dictionary<Type, HashSet<string>>();
            foreach (var raw in lines)
            {
                result.Checked++;
                var line = Member(raw, out var owners);
                if (owners != null)
                {
                    if (owners.Length == 0)
                    {
                        result.Malformed.Add(raw);
                        continue;
                    }

                    result.Owned++;
                    if (owners[0] != CoreOwner)
                        result.ModuleOwned++;
                }

                if (line.Length < 3 || line[1] != ' ')
                {
                    result.Malformed.Add(raw);
                    continue;
                }

                var kind = line[0];
                var body = line.Substring(2);
                bool missing;
                if (kind == 'T')
                {
                    result.Types++;
                    missing = ResolveType(proxy, body, typeCache) == null;
                }
                else
                {
                    var sep = body.IndexOf("::", StringComparison.Ordinal);
                    if ((kind != 'M' && kind != 'F') || sep <= 0)
                    {
                        result.Malformed.Add(raw);
                        continue;
                    }

                    if (kind == 'M')
                        result.Methods++;
                    else
                        result.Fields++;

                    var type = ResolveType(proxy, body.Substring(0, sep), typeCache);
                    missing = type == null || !HasMember(type, kind, body.Substring(sep + 2), memberCache);
                }

                if (!missing)
                    continue;
                result.Missing.Add(raw);
                if (owners == null || owners[0] == CoreOwner)
                {
                    result.CoreMissing.Add(raw);
                    continue;
                }

                foreach (var o in owners)
                {
                    result.ModuleMissing.TryGetValue(o, out int n);
                    result.ModuleMissing[o] = n + 1;
                }
            }

            return result;
        }

        private static Type? ResolveType(Assembly proxy, string name, Dictionary<string, Type?> cache)
        {
            if (cache.TryGetValue(name, out var type))
                return type;
            try
            {
                type = proxy.GetType(name.Replace('/', '+'), false, false);
            }
            catch
            {
                type = null;
            }

            cache[name] = type;
            return type;
        }

        // The member key is "name(params)...:ret" or "name:type"; it is looked up on the type and its base types (and,
        // for an interface, its base interfaces), declared members only at each level.
        private static bool HasMember(Type type, char kind, string key, Dictionary<Type, HashSet<string>> cache)
        {
            var chain = new List<Type>();
            for (var t = type; t != null; t = t.BaseType)
                chain.Add(t);
            if (type.IsInterface)
                chain.AddRange(type.GetInterfaces());

            foreach (var t in chain)
            {
                if (!cache.TryGetValue(t, out var keys))
                {
                    keys = DeclaredKeys(t);
                    cache[t] = keys;
                }

                if (keys.Contains(kind + key))
                    return true;
            }

            return false;
        }

        private static HashSet<string> DeclaredKeys(Type t)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var c in t.GetConstructors(Declared))
                    keys.Add("M" + MethodKey(c.Name, c.GetParameters(), 0, "System.Void"));
                foreach (var m in t.GetMethods(Declared))
                    keys.Add("M" + MethodKey(m.Name, m.GetParameters(), m.IsGenericMethodDefinition ? m.GetGenericArguments().Length : 0, TypeKey(m.ReturnType)));
                foreach (var f in t.GetFields(Declared))
                    keys.Add("F" + f.Name + ":" + TypeKey(f.FieldType));
            }
            catch
            {
                // A type whose members cannot be enumerated simply provides no members: its references count as missing.
            }

            return keys;
        }

        public static string MethodKey(string name, ParameterInfo[] parameters, int genericCount, string returnKey)
        {
            var sb = new StringBuilder(name).Append('(');
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append(TypeKey(parameters[i].ParameterType));
            }

            sb.Append(')');
            if (genericCount > 0)
                sb.Append('`').Append(genericCount);
            return sb.Append(':').Append(returnKey).ToString();
        }

        public static string TypeKey(Type t)
        {
            if (t.IsByRef)
                return TypeKey(t.GetElementType()!) + "&";
            if (t.IsPointer)
                return TypeKey(t.GetElementType()!) + "*";
            if (t.IsArray)
                return TypeKey(t.GetElementType()!) + (t.IsSZArray ? "[]" : "[" + new string(',', t.GetArrayRank() - 1) + "]");
            if (t.IsFunctionPointer)
                return "fnptr";
            if (t.IsGenericParameter)
                return (t.DeclaringMethod != null ? "!!" : "!") + t.GenericParameterPosition;
            if (t.IsGenericType)
            {
                var definition = t.IsGenericTypeDefinition ? t : t.GetGenericTypeDefinition();
                var args = t.GetGenericArguments();
                var sb = new StringBuilder(TypeName(definition)).Append('<');
                for (var i = 0; i < args.Length; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    sb.Append(TypeKey(args[i]));
                }

                return sb.Append('>').ToString();
            }

            return TypeName(t);
        }

        public static string TypeName(Type t)
        {
            if (t.IsNested && t.DeclaringType != null)
                return TypeName(t.DeclaringType) + "/" + t.Name;
            return string.IsNullOrEmpty(t.Namespace) ? t.Name : t.Namespace + "." + t.Name;
        }
    }
}
