// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// HookHub, the parts' only install route (migration design 1.4; infra.md 3.3; decisions D-M1-03, D-M1-22, D-M1-23; batch
// B3a). Parts call the members that build/hookhub-api.tsv lists (the parts pass and G-PARITY read the same list); this
// file is that surface. ModuleHost's side (transactions, journal, rollback, adoption, install list) is in
// HookHub.Journal.cs, the keys in HookHub.Keys.cs.
//
// Designators (D-M1-23 arguments; the parts pass resolves the same members statically):
//   Method(Type, name, params Type[] args)  a method declared by the type (any access, static or instance). No argument
//                                           types: the name is unique among the type's declared methods. With types: the
//                                           parameter types match exactly (a by-reference parameter as T.MakeByRefType()).
//                                           M1 B3c (gap G-B3-9): typeof(void) as the one argument type names the
//                                           parameterless overload of an overloaded name (Method(typeof(T), nameof(T.M),
//                                           typeof(void))); an empty array still means "no types given". typeof(void)
//                                           next to other types is an error. The parts pass resolves the same way, and
//                                           G-PARITY pairs it with an SRC lookup by Type.EmptyTypes.
//   Ctor(Type, params Type[] args)          an instance constructor, the same rules (typeof(void): the parameterless one)
//   Getter / Setter(Type, name)             the accessor of a property the type declares
//   Explicit(Type iface, name, Type impl)   impl's implementation of iface.name (the interface map)
//   Dccm(type, member, signature)           a DCCM-internal member, the type by full name in a loaded DCCM assembly
//                                           (ModCore*, HaxeProxy, HashlinkSharp, HashlinkNET.*), the signature as the
//                                           comma-joined parameter type keys (HookHub.Keys.cs)
//   Nested(Type, prefix)                    the one compiler-made method of the type or a type nested in it whose name
//                                           starts with the prefix (a closure such as Opt's <IsSyncMobByType>b__)
//   Event(Type, name)                       a native event the type declares
//   Prefix / Postfix / Finalizer / Transpiler(Type, name, priority, before, after)
//                                           the static method of a part type as a HarmonyMethod with that order data
// The designator contract (gap G-B3-5; build/lib/PartsPass.cs header): every designator returns its member or throws
// (ArgumentNullException for a null argument, MissingMemberException when nothing or more than one member matches); it
// never returns null. "No patch method" is written `name == null ? null : HookHub.Prefix(t, name)`, which never calls the
// designator with null.
// Installs: Patch(ModuleId, Harmony, target, prefix, postfix, transpiler, finalizer) is Harmony.Patch with the part's own
// Harmony instance (owner ids, priorities, before/after unchanged, 1.4 item 1) plus the journal record of each patch it
// left on the target; AddEvent(ModuleId, EventInfo, handler, probe) is EventInfo.AddEventHandler(null, handler), the
// delegate never wrapped (1.4 item 6); ReversePatch(ModuleId, original, standin) is Harmony.ReversePatch(original, new
// HarmonyMethod(standin)) (gap G-B3-8: the route of the three SRC reverse patches, HotPaths.cs:110, OptHostMobs.cs:77-78).
// Uninstalls keep the shapes G-PARITY pairs one to one (gap G-B3-4; ILParity.cs UnpatchArguments, RemoveArguments):
//   Unpatch(ModuleId, Harmony)                                          = Harmony.UnpatchSelf()
//   Unpatch(ModuleId, Harmony, MethodBase, HarmonyPatchType, string id) = Harmony.Unpatch(original, type, id)
//   Unpatch(ModuleId, Harmony, MethodBase, MethodInfo patch)            = Harmony.Unpatch(original, patch)
//   Remove(ModuleId, EventInfo, Delegate)                               = EventInfo.RemoveEventHandler(null, handler)
// each followed by the journal update (the records it removed are "undone by the part"; one of another module is a
// takeover, 1.4 item 7). HookHub never invokes a MethodBase or MethodInfo it is given (gap G-B3-6: a multi-target patch
// method named in an uninstall is resolved to its generated entry when it has several targets).
// Report: Matched(slot, sites) is the transpiler count of D-M1-22 (the build rewrites the parts' Matched(sites) to it,
// slot = the transpiler's build/transpilers.tsv row). The first report of a slot made inside its owner's own Patch of that
// target decides (ok, or MISMATCH: the owner's transaction is failed, and Patch throws after Harmony returned); every later
// report (another module's Patch re-runs the transpiler, a rollback, an uninstall) is compared and logged only. Matched
// never throws and never rolls anything back.
// Log lines (after LogPrefix; docs/log-grammar.md lists them from batch B3 on) go to the sink ModuleHost configures.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace TwinCells.Platform
{
    public static partial class HookHub
    {
        /// <summary>The prefix of HookHub's log lines (ModuleHost writes it before every line of the sink).</summary>
        public const string LogPrefix = "[TwinCells.HookHub] ";

        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        // ---------------------------------------------------------------- target designators
        public static MethodBase Method(Type type, string name, params Type[] args)
        {
            Need(type, nameof(type));
            Need(name, nameof(name));
            var found = type.GetMethods(Declared).Where(m => m.Name == name && TypesMatch(m, args)).Cast<MethodBase>().ToList();
            return One(found, type, name, args);
        }

        public static MethodBase Ctor(Type type, params Type[] args)
        {
            Need(type, nameof(type));
            var found = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(c => TypesMatch(c, args)).Cast<MethodBase>().ToList();
            return One(found, type, ".ctor", args);
        }

        public static MethodBase Getter(Type type, string name) => Accessor(type, name, true);

        public static MethodBase Setter(Type type, string name) => Accessor(type, name, false);

        public static MethodBase Explicit(Type iface, string name, Type impl)
        {
            Need(iface, nameof(iface));
            Need(name, nameof(name));
            Need(impl, nameof(impl));
            if (!iface.IsInterface || !iface.IsAssignableFrom(impl))
                throw new MissingMemberException(TypeKey(impl) + " does not implement " + TypeKey(iface));
            var map = impl.GetInterfaceMap(iface);
            var found = new List<MethodBase>();
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
                if (map.InterfaceMethods[i].Name == name && map.TargetMethods[i].DeclaringType == impl)
                    found.Add(map.TargetMethods[i]);
            return One(found, impl, TypeKey(iface) + "." + name, null);
        }

        /// <summary>The DCCM assemblies Dccm looks in (by simple name), in this order.</summary>
        private static readonly string[] DccmAssemblies = { "ModCore", "ModCore.Common", "ModCore.Native", "HaxeProxy", "HashlinkSharp", "HashlinkNET.Bytecode", "HashlinkNET.Compiler" };

        public static MethodBase Dccm(string type, string member, string signature)
        {
            Need(type, nameof(type));
            Need(member, nameof(member));
            Need(signature, nameof(signature));
            Type? t = null;
            var loaded = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var name in DccmAssemblies)
            {
                foreach (var a in loaded)
                {
                    if (!string.Equals(a.GetName().Name, name, StringComparison.Ordinal))
                        continue;
                    t = a.GetType(type, false);
                    if (t != null)
                        break;
                }

                if (t != null)
                    break;
            }

            if (t == null)
                throw new MissingMemberException("DCCM type " + type + " is not in a loaded DCCM assembly (" + string.Join(", ", DccmAssemblies) + ")");
            IEnumerable<MethodBase> all = member == ".ctor"
                ? t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                : t.GetMethods(Declared).Where(m => m.Name == member);
            var found = all.Where(m => string.Join(",", m.GetParameters().Select(p => TypeKey(p.ParameterType))) == signature).ToList();
            var r = One(found, t, member + "(" + signature + ")", null);
            Remember(r, "dccm:" + type + "::" + member + "(" + signature + ")");
            return r;
        }

        public static MethodBase Nested(Type type, string prefix)
        {
            Need(type, nameof(type));
            Need(prefix, nameof(prefix));
            if (prefix.Length == 0)
                throw new ArgumentException("an empty prefix names every method", nameof(prefix));
            var found = new List<MethodBase>();
            void Scan(Type t)
            {
                foreach (var m in t.GetMethods(Declared))
                    if (m.Name.StartsWith(prefix, StringComparison.Ordinal))
                        found.Add(m);
                foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    Scan(n);
            }

            Scan(type);
            var r = One(found, type, prefix + "*", null);
            Remember(r, TypeKey(type) + "::" + prefix + "*");
            return r;
        }

        // ---------------------------------------------------------------- event designator
        public static EventInfo Event(Type type, string name)
        {
            Need(type, nameof(type));
            Need(name, nameof(name));
            return type.GetEvent(name, Declared) ?? throw new MissingMemberException(TypeKey(type) + " declares no event " + name);
        }

        // ---------------------------------------------------------------- patch designators
        public static HarmonyMethod Prefix(Type type, string name, int priority = -1, string[]? before = null, string[]? after = null) =>
            PatchMethod(type, name, priority, before, after);

        public static HarmonyMethod Postfix(Type type, string name, int priority = -1, string[]? before = null, string[]? after = null) =>
            PatchMethod(type, name, priority, before, after);

        public static HarmonyMethod Finalizer(Type type, string name, int priority = -1, string[]? before = null, string[]? after = null) =>
            PatchMethod(type, name, priority, before, after);

        public static HarmonyMethod Transpiler(Type type, string name, int priority = -1, string[]? before = null, string[]? after = null) =>
            PatchMethod(type, name, priority, before, after);

        // ---------------------------------------------------------------- installs
        public static void Patch(ModuleId module, Harmony harmony, MethodBase target, HarmonyMethod? prefix = null, HarmonyMethod? postfix = null,
                                 HarmonyMethod? transpiler = null, HarmonyMethod? finalizer = null)
        {
            Need(harmony, nameof(harmony));
            Need(target, nameof(target));
            if (prefix == null && postfix == null && transpiler == null && finalizer == null)
                throw new ArgumentException("HookHub.Patch without a patch method");
            InstallPatch(module, harmony, target, prefix, postfix, transpiler, finalizer);
        }

        public static void AddEvent(ModuleId module, EventInfo ev, Delegate handler, MethodBase? probe = null)
        {
            Need(ev, nameof(ev));
            Need(handler, nameof(handler));
            InstallEvent(module, ev, handler, probe);
        }

        /// <summary>Harmony.ReversePatch(original, new HarmonyMethod(standin)) for a part's stand-in method (gap G-B3-8).
        /// Journaled as kind "reverse" (no rollback step: the copy replaces the part's own stand-in body, which nothing else
        /// calls once the module is rolled back).</summary>
        public static MethodInfo ReversePatch(ModuleId module, MethodBase original, MethodBase standin)
        {
            Need(original, nameof(original));
            Need(standin, nameof(standin));
            var stub = standin as MethodInfo ?? throw new ArgumentException("the stand-in is a method, not a constructor", nameof(standin));
            return InstallReverse(module, original, stub);
        }

        // ---------------------------------------------------------------- uninstalls (G-PARITY shapes, gap G-B3-4)
        /// <summary>Harmony.UnpatchSelf() of the part's own instance.</summary>
        public static void Unpatch(ModuleId module, Harmony harmony)
        {
            Need(harmony, nameof(harmony));
            CheckModule(module);
            harmony.UnpatchSelf();
            AfterUnpatch(module, null, null, null, harmony.Id, "UnpatchSelf");
        }

        /// <summary>Harmony.Unpatch(original, type, harmonyID).</summary>
        public static void Unpatch(ModuleId module, Harmony harmony, MethodBase original, HarmonyPatchType type, string harmonyID = "*")
        {
            Need(harmony, nameof(harmony));
            Need(original, nameof(original));
            Need(harmonyID, nameof(harmonyID));
            CheckModule(module);
            harmony.Unpatch(original, type, harmonyID);
            AfterUnpatch(module, original, type, null, harmonyID, "Unpatch");
        }

        /// <summary>Harmony.Unpatch(original, patch). The patch method is compared, never invoked (gap G-B3-6).</summary>
        public static void Unpatch(ModuleId module, Harmony harmony, MethodBase original, MethodInfo patch)
        {
            Need(harmony, nameof(harmony));
            Need(original, nameof(original));
            Need(patch, nameof(patch));
            CheckModule(module);
            patch = CounterEntryForUnpatch(original, patch);
            harmony.Unpatch(original, patch);
            AfterUnpatch(module, original, null, patch, "*", "Unpatch");
        }

        /// <summary>EventInfo.RemoveEventHandler(null, handler). Only for an event that had an add, also one that threw: the
        /// first removal on a function that nobody has hooked leaves DCCM's redirect on (see NativeHookRoutes).</summary>
        public static void Remove(ModuleId module, EventInfo ev, Delegate handler)
        {
            Need(ev, nameof(ev));
            Need(handler, nameof(handler));
            CheckModule(module);
            ev.RemoveEventHandler(null, handler);
            AfterRemove(module, ev, handler);
        }

        // ---------------------------------------------------------------- transpiler report (D-M1-22)
        /// <summary>The source form a transpiler writes; the build rewrites it to Matched(slot, sites). A call that reaches
        /// run time has no slot: it is logged and counts nowhere.</summary>
        public static void Matched(int sites)
        {
            try
            {
                Emit("transpiler report without a slot: sites=" + sites.ToString(CultureInfo.InvariantCulture) + " (ignored; the build inserts the slot)");
            }
            catch
            {
                // a report never throws into a transpiler
            }
        }

        /// <summary>The count of a reported transpiler (the build inserts the slot of its build/transpilers.tsv row).</summary>
        public static void Matched(int slot, int sites)
        {
            try
            {
                Report(slot, sites);
            }
            catch
            {
                // a report never throws into a transpiler
            }
        }

        /// <summary>M1 B7a (gap G3-P-4: part 23's one transpiler method on two targets, two build/transpilers.tsv rows): the
        /// count of a reported transpiler that has a row per target. The build inserts the first slot of the method's rows and
        /// passes the transpiler's own `MethodBase __originalMethod` (Harmony gives it the method being rebuilt); the report
        /// goes to the row of the same part and transpiler whose target is that method, so an install, a re-run and a
        /// rollback of either target are judged against their own slot. A method that is no target of those rows is logged
        /// and counts nowhere. Never throws.</summary>
        public static void Matched(int slot, int sites, MethodBase original)
        {
            try
            {
                ReportFor(slot, sites, original);
            }
            catch
            {
                // a report never throws into a transpiler
            }
        }

        // ---------------------------------------------------------------- helpers
        private static MethodBase Accessor(Type type, string name, bool getter)
        {
            Need(type, nameof(type));
            Need(name, nameof(name));
            // M1 B3 fixes round 2 (verifier finding "Getter/Setter throw AmbiguousMatchException"): the properties of that
            // name are selected here (Type.GetProperty throws AmbiguousMatchException for two, such as two indexers named
            // Item), so the contract's MissingMemberException holds for more than one match too
            var props = type.GetProperties(Declared).Where(x => x.Name == name).ToList();
            if (props.Count > 1)
                throw new MissingMemberException(TypeKey(type) + "::" + name + ": " + props.Count.ToString(CultureInfo.InvariantCulture) + " properties of that name match (an indexer overload; use Method with the accessor's name and types)");
            var p = props.Count == 1 ? props[0] : null;
            var m = p == null ? null : getter ? p.GetGetMethod(true) : p.GetSetMethod(true);
            return m ?? throw new MissingMemberException(TypeKey(type) + " declares no property " + name + " with a " + (getter ? "getter" : "setter"));
        }

        private static HarmonyMethod PatchMethod(Type type, string name, int priority, string[]? before, string[]? after)
        {
            Need(type, nameof(type));
            Need(name, nameof(name));
            var found = type.GetMethods(Declared).Where(m => m.Name == name).ToList();
            var m = (MethodInfo)One(found.Cast<MethodBase>().ToList(), type, name, null);
            if (!m.IsStatic)
                throw new MissingMemberException(TypeKey(type) + "::" + name + " is not static (a patch method is)");
            return new HarmonyMethod(m) { priority = priority, before = before, after = after };
        }

        private static bool TypesMatch(MethodBase m, Type[]? args)
        {
            if (args == null || args.Length == 0)
                return true;
            var ps = m.GetParameters();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == null)
                    throw new ArgumentNullException("args", "argument type " + i.ToString(CultureInfo.InvariantCulture) + " is null");
                if (args[i] == typeof(void) && args.Length != 1)
                    throw new ArgumentException("typeof(void) names the parameterless overload only as the one argument type", "args");
            }

            // gap G-B3-9: typeof(void) alone names the parameterless overload
            if (args.Length == 1 && args[0] == typeof(void))
                return ps.Length == 0;
            if (ps.Length != args.Length)
                return false;
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i].ParameterType != args[i])
                    return false;
            }

            return true;
        }

        private static MethodBase One(List<MethodBase> found, Type type, string what, Type[]? args)
        {
            if (found.Count == 1)
                return found[0];
            string sig = args == null || args.Length == 0 ? string.Empty : "(" + string.Join(",", args.Select(a => a == null ? "null" : TypeKey(a))) + ")";
            throw new MissingMemberException(TypeKey(type) + "::" + what + sig + ": " +
                                             (found.Count == 0 ? "no such member" : found.Count.ToString(CultureInfo.InvariantCulture) + " members match; pass the argument types"));
        }

        private static void Need(object? value, string name)
        {
            if (value == null)
                throw new ArgumentNullException(name, "HookHub designators and installs take no null (the designator contract: a member or an exception)");
        }
    }
}
