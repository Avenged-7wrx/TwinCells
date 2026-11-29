// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// Gate G6 (M1 rules): read-only metadata facts of a compiled assembly with System.Reflection.Metadata. Nothing from the
// inspected assembly is loaded for execution. Complements build/gates/ProxyRefs.cs (assembly refs, #US heap, member
// reference names, old-name attribute blobs), which G6 also uses and which stays unchanged for build.ps1 and G8.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace TwinCells.Gates
{
    public static class G6Meta
    {
        static T With<T>(string path, Func<MetadataReader, T> f)
        {
            using var fs = File.OpenRead(path);
            using var pe = new PEReader(fs);
            return f(pe.GetMetadataReader());
        }

        static string DefName(MetadataReader r, TypeDefinitionHandle h, char nestSep)
        {
            var t = r.GetTypeDefinition(h);
            var dt = t.GetDeclaringType();
            if (!dt.IsNil) return DefName(r, dt, nestSep) + nestSep + r.GetString(t.Name);
            var ns = r.GetString(t.Namespace);
            return (ns.Length > 0 ? ns + "." : "") + r.GetString(t.Name);
        }

        /// <summary>The simple name of the assembly (AssemblyDef).</summary>
        public static string AssemblyName(string path) => With(path, r => r.GetString(r.GetAssemblyDefinition().Name));

        /// <summary>Full names of every TypeDef, nested types joined with <paramref name="nestSep"/> ('+' = reflection form).</summary>
        public static string[] TypeDefNames(string path, char nestSep) => With(path, r =>
            r.TypeDefinitions.Select(h => DefName(r, h, nestSep)).ToArray());

        /// <summary>
        /// Every metadata name that can carry an identifier: "typedef", "typeref" (namespace and name), "method", "field",
        /// "property", "event", "memberref" rows as "kind TAB name". Namespaces are reported as their own "namespace" rows.
        /// </summary>
        public static string[] Names(string path) => With(path, r =>
        {
            var rows = new List<string>();
            var namespaces = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var h in r.TypeDefinitions)
            {
                var t = r.GetTypeDefinition(h);
                rows.Add("typedef\t" + r.GetString(t.Name));
                var ns = r.GetString(t.Namespace); if (ns.Length > 0) namespaces.Add(ns);
                foreach (var m in t.GetMethods()) rows.Add("method\t" + r.GetString(r.GetMethodDefinition(m).Name));
                foreach (var f in t.GetFields()) rows.Add("field\t" + r.GetString(r.GetFieldDefinition(f).Name));
                foreach (var p in t.GetProperties()) rows.Add("property\t" + r.GetString(r.GetPropertyDefinition(p).Name));
                foreach (var e in t.GetEvents()) rows.Add("event\t" + r.GetString(r.GetEventDefinition(e).Name));
            }
            foreach (var h in r.TypeReferences)
            {
                var t = r.GetTypeReference(h);
                rows.Add("typeref\t" + r.GetString(t.Name));
                var ns = r.GetString(t.Namespace); if (ns.Length > 0) namespaces.Add(ns);
            }
            foreach (var h in r.MemberReferences) rows.Add("memberref\t" + r.GetString(r.GetMemberReference(h).Name));
            foreach (var ns in namespaces) rows.Add("namespace\t" + ns);
            return rows.ToArray();
        });

        /// <summary>The value blob of every custom attribute, decoded as UTF-8 (SerStrings are UTF-8; other bytes are noise).</summary>
        public static string[] AttributeBlobTexts(string path) => With(path, r =>
            r.CustomAttributes.Select(h => System.Text.Encoding.UTF8.GetString(r.GetBlobBytes(r.GetCustomAttribute(h).Value)).Replace('\0', ' ')).ToArray());
    }
}
