// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// HookHub keys (batch B3a): the run-time spelling of the keys the parts pass writes into build/patch-targets.txt,
// build/patch-methods.tsv and the target column of build/transpilers.tsv (build/lib/PartsPass.cs TypeKey, MethodKey and
// the TargetV keys of EvalDesignator). HookHub needs them to find, for a target it patches, the transpilers.tsv row of a
// transpiler (slot and expected count) and the counter cells of patch-methods.tsv it binds and marks installed.
//   type    "Namespace.Name" (Name = metadata name, so generic definitions keep their `N); nested "Outer/Inner"; a
//           constructed generic "Head<Arg1,Arg2>" (the arguments of every enclosing type, outermost first); arrays
//           "Elem[]" / "Elem[,]"; pointers "Elem*"; generic parameters "!n" (type) and "!!n" (method)
//   method  "<type>::<Name>" (patch methods, probes, transpilers, transpiler helpers)
//   target  "<type>::<Name>(<param>,<param>)" with ".ctor" for constructors and "&" after a by-reference parameter;
//           "event:<type>::<name>" for a native event
// HookHub.Dccm and HookHub.Nested targets have keys of their own in the pass ("dccm:<type>::<member>(<sig>)",
// "<type>::<prefix>*"); their designators remember that key for the MethodBase they return (DesignatorKeys).
// tests/offline/hookhub compares these keys with the parts pass's keys for the same members.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace TwinCells.Platform
{
    public static partial class HookHub
    {
        // Dccm and Nested designators: the parts-pass key of the member they returned (weak: the MethodBase decides).
        private static readonly ConditionalWeakTable<MethodBase, string> DesignatorKeys = new ConditionalWeakTable<MethodBase, string>();

        /// <summary>The parts pass's type key of <paramref name="t"/> (PartsPass.TypeKey).</summary>
        public static string TypeKey(Type t)
        {
            if (t == null)
                throw new ArgumentNullException(nameof(t));
            if (t.IsByRef)
                return TypeKey(t.GetElementType()!) + "&";
            if (t.IsArray)
                return TypeKey(t.GetElementType()!) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
            if (t.IsPointer)
                return TypeKey(t.GetElementType()!) + "*";
            if (t.IsGenericParameter)
                return (t.DeclaringMethod != null ? "!!" : "!") + t.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
            var def = t.IsGenericType && !t.IsGenericTypeDefinition ? t.GetGenericTypeDefinition() : t;
            string head = def.IsNested && def.DeclaringType != null
                ? TypeKey(def.DeclaringType) + "/" + def.Name
                : (string.IsNullOrEmpty(def.Namespace) ? string.Empty : def.Namespace + ".") + def.Name;
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
                head += "<" + string.Join(",", t.GetGenericArguments().Select(TypeKey)) + ">";
            return head;
        }

        /// <summary>"Type::Name" of a method (PartsPass.MethodKey): patch methods, probes, transpilers, helpers.</summary>
        public static string MethodKey(MethodBase m)
        {
            if (m == null)
                throw new ArgumentNullException(nameof(m));
            var owner = m.DeclaringType ?? throw new ArgumentException("a method without a declaring type", nameof(m));
            return TypeKey(owner.IsGenericType && !owner.IsGenericTypeDefinition ? owner.GetGenericTypeDefinition() : owner) + "::" + m.Name;
        }

        /// <summary>The target key of a patched member, as the parts pass writes it for a typed target (or the key a
        /// Dccm/Nested designator remembered for it).</summary>
        public static string TargetKey(MethodBase m)
        {
            if (m == null)
                throw new ArgumentNullException(nameof(m));
            if (DesignatorKeys.TryGetValue(m, out var remembered))
                return remembered;
            var owner = m.DeclaringType ?? throw new ArgumentException("a method without a declaring type", nameof(m));
            var sb = new StringBuilder();
            sb.Append(TypeKey(owner)).Append("::").Append(m.Name).Append('(');
            var ps = m.GetParameters();
            for (int i = 0; i < ps.Length; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append(TypeKey(ps[i].ParameterType));
            }

            return sb.Append(')').ToString();
        }

        /// <summary>"event:&lt;type&gt;::&lt;name&gt;" (the key of HookHub.Event in the parts pass).</summary>
        public static string EventKey(EventInfo e)
        {
            if (e == null)
                throw new ArgumentNullException(nameof(e));
            var owner = e.DeclaringType ?? throw new ArgumentException("an event without a declaring type", nameof(e));
            return "event:" + TypeKey(owner) + "::" + e.Name;
        }

        private static void Remember(MethodBase m, string key)
        {
            DesignatorKeys.AddOrUpdate(m, key);
        }
    }
}
