// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// G9's own loader (migration design section 10, item 12). build/gates/G9.ps1 compiles each in-process suite (the platform
// suite now, the ProtocolReplay suite now, the bound suites from batch B5) under its exact assembly name, without the
// GUID suffix of build/gates/Compile-InMemory.ps1, so the InternalsVisibleTo grants of TwinCells.dll apply; it then loads
// the suite into one collectible G9LoadContext per suite. The context resolves the suite's dependencies (TwinCells.dll of
// the build, the DCCM host DLLs and the runtime GameProxy of the build's RefDir) by simple name from the files it is given
// and leaves everything else (the framework, Roslyn) to the default context. Loaded by G9.ps1 with Add-Type.
// B2 review round 1 (finding "the replay suite's collectible context never unloads, and G9 never checks that it does"):
// G9Runner runs one suite inside a G9LoadContext from C# (no PowerShell variable holds a suite object), unloads the context
// and returns only a weak reference to it, so WaitUnloaded can tell whether the context really went away. G9.ps1 runs each
// in-process suite this way in a child pwsh of its own (build/gates/G9InProc.ps1). M1 B5a: a bound-suite mode that patches
// with HarmonyX runs through G9Runner.RunDefault in the child's default context instead (G9.ps1 $DefaultContext).
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;

namespace TwinCells.Gates
{
    public sealed class G9LoadContext : AssemblyLoadContext
    {
        private readonly Dictionary<string, string> _files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public G9LoadContext(string suite, IEnumerable<string> dependencyFiles) : this(suite, dependencyFiles, true)
        {
        }

        /// <summary>M1 B6b (gap G5-B6-3): a non-collectible context of the same files for the modes HarmonyX patches from
        /// (G9Runner.RunDefault).</summary>
        public G9LoadContext(string suite, IEnumerable<string> dependencyFiles, bool collectible) : base("twincells-g9-" + suite + (collectible ? "" : "-own"), isCollectible: collectible)
        {
            foreach (var f in dependencyFiles)
            {
                string? name;
                try { name = AssemblyName.GetAssemblyName(f).Name; }
                catch (BadImageFormatException) { continue; }       // native DLLs of the host folder
                if (name != null && !_files.ContainsKey(name))
                    _files[name] = f;
            }
        }

        /// <summary>Simple names this context resolved from its own files, in load order.</summary>
        public List<string> Resolved { get; } = new List<string>();

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name != null && _files.TryGetValue(assemblyName.Name, out var path))
            {
                Resolved.Add(assemblyName.Name);
                return LoadFromAssemblyPath(path);
            }

            return null;
        }

        /// <summary>Loads the compiled suite image and checks that the loaded name is exactly the one it was compiled for.</summary>
        public Assembly LoadSuite(byte[] image, string exactName)
        {
            var assembly = LoadFromStream(new MemoryStream(image, false));
            var loaded = assembly.GetName().Name;
            if (!string.Equals(loaded, exactName, StringComparison.Ordinal))
                throw new InvalidOperationException("loaded assembly is named '" + loaded + "', expected exactly '" + exactName + "'");
            return assembly;
        }
    }

    /// <summary>What one suite run left behind: its result lines, the names its context resolved, the error (if any).</summary>
    public sealed class G9RunResult
    {
        public List<string> Lines { get; } = new List<string>();
        public List<string> Resolved { get; } = new List<string>();
        public string? Error { get; set; }
    }

    public static class G9Runner
    {
        /// <summary>Loads the suite image into a new G9LoadContext, invokes entryType.entryMethod(assembly[, settings]),
        /// copies its result lines (strings) into <paramref name="result"/>, unloads the context and returns a weak
        /// reference to it. Nothing of the suite outlives this call unless something outside the context roots it.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static WeakReference Run(string suite, byte[] image, string exactName, string[] dependencyFiles, string entryType, string entryMethod,
                                        IReadOnlyDictionary<string, string>? settings, G9RunResult result)
        {
            var ctx = new G9LoadContext(suite, dependencyFiles);
            var weak = new WeakReference(ctx, trackResurrection: true);
            try
            {
                var asm = ctx.LoadSuite(image, exactName);
                var type = asm.GetType(entryType, true)!;
                var method = type.GetMethod(entryMethod) ?? throw new MissingMethodException(entryType, entryMethod);
                object? lines = settings == null ? method.Invoke(null, new object[] { asm }) : method.Invoke(null, new object[] { asm, settings });
                if (lines is IEnumerable e)
                    foreach (var l in e)
                        result.Lines.Add(l?.ToString() ?? string.Empty);
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                result.Error = inner.GetType().Name + ": " + inner.Message;
            }
            finally
            {
                result.Resolved.AddRange(ctx.Resolved);
                ctx.Unload();
            }

            return weak;
        }

        /// <summary>M1 B5a (G9 kind bound, a mode whose spec says context "default"): HarmonyX cannot patch from a
        /// collectible context (measured: MonoMod.Core's JIT hook setup, ILGeneratorShim.ILGeneratorBuilder.GenerateProxy,
        /// resolves a MonoMod.Utils type by name from a non-collectible assembly, and the runtime refuses: NotSupportedException
        /// "Resolving to a collectible assembly is not supported", FileLoadException 0x80131515; G9.ps1 $DefaultContext),
        /// so such a mode runs in a context that never unloads; the process ends after the suite (G9.ps1 lists the reviewed
        /// exemption and its cause).
        /// M1 B6b (gap G5-B6-3, B5 review round 1 finding R1-F9): the mode ran in the child's default context through
        /// Assembly.LoadFrom and AssemblyResolve, which fires only for a name the process has not loaded yet, so an assembly
        /// pwsh had loaded before the suite (Newtonsoft.Json: pwsh 7.6.9 loads its own copy at start-up, VERIFIED) was bound
        /// instead of RefDir's pinned file. Now the mode runs in a non-collectible G9LoadContext of its own with the same files
        /// as a collectible run (the suite's dependency files by simple name, everything else from the default context), its
        /// contextual reflection context entered for the run (so names that HarmonyX and MonoMod resolve at run time resolve
        /// through it too); after the run every reference of every assembly the context holds whose simple name is a suite
        /// file must bind, in that context, to that file, else the run fails ("binds ... not the suite's file").</summary>
        public static void RunDefault(string suite, string imagePath, string exactName, string[] dependencyFiles, string entryType, string entryMethod,
                                      IReadOnlyDictionary<string, string>? settings, G9RunResult result)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in dependencyFiles)
            {
                string? name;
                try { name = AssemblyName.GetAssemblyName(f).Name; }
                catch (BadImageFormatException) { continue; }       // native DLLs of the host folder
                if (name != null && !files.ContainsKey(name))
                    files[name] = f;
            }

            var ctx = new G9LoadContext(suite, dependencyFiles, false);
            try
            {
                using (ctx.EnterContextualReflection())
                {
                    var asm = ctx.LoadSuite(File.ReadAllBytes(imagePath), exactName);
                    var type = asm.GetType(entryType, true)!;
                    var method = type.GetMethod(entryMethod) ?? throw new MissingMethodException(entryType, entryMethod);
                    object? lines = settings == null ? method.Invoke(null, new object[] { asm }) : method.Invoke(null, new object[] { asm, settings });
                    if (lines is IEnumerable e)
                        foreach (var l in e)
                            result.Lines.Add(l?.ToString() ?? string.Empty);
                }

                // the names the run itself resolved (the check below may load more)
                result.Resolved.AddRange(ctx.Resolved);
                var wrong = BindingProblems(ctx, files);
                if (wrong.Count > 0)
                    result.Error = "the suite's context " + string.Join("; ", wrong);
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                result.Error = inner.GetType().Name + ": " + inner.Message;
                if (result.Resolved.Count == 0)
                    result.Resolved.AddRange(ctx.Resolved);
            }
        }

        /// <summary>M1 B6b (gap G5-B6-3): every reference of the context's assemblies that names a suite file binds, in that
        /// context, to that file (a substitute bound from the default context, or from another path, is listed).</summary>
        public static List<string> BindingProblems(AssemblyLoadContext ctx, IReadOnlyDictionary<string, string> files)
        {
            var problems = new List<string>();
            var checkedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in new List<Assembly>(ctx.Assemblies))
            {
                foreach (var r in a.GetReferencedAssemblies())
                {
                    if (r.Name == null || !files.TryGetValue(r.Name, out var file) || !checkedNames.Add(r.Name))
                        continue;
                    string where;
                    try
                    {
                        var bound = ctx.LoadFromAssemblyName(r);
                        var loc = bound.Location;
                        if (AssemblyLoadContext.GetLoadContext(bound) == ctx && string.Equals(Path.GetFullPath(loc), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                            continue;
                        where = (loc.Length == 0 ? "(no file)" : loc) + " in context " + (AssemblyLoadContext.GetLoadContext(bound)?.Name ?? "?");
                    }
                    catch (Exception ex)
                    {
                        where = "nothing (" + ex.GetType().Name + ": " + ex.Message + ")";
                    }

                    problems.Add("binds " + r.Name + " (referenced by " + a.GetName().Name + ") to " + where + ", not the suite's file " + file);
                }
            }

            return problems;
        }

        /// <summary>Forces up to <paramref name="maxRounds"/> collections; returns the round after which the context was
        /// gone (1 = the first), or -1 when it is still alive.</summary>
        public static int WaitUnloaded(WeakReference weak, int maxRounds)
        {
            for (int i = 1; i <= maxRounds; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (!weak.IsAlive)
                    return i;
                Thread.Sleep(50);
            }

            return -1;
        }
    }

    public static class G9Metadata
    {
        /// <summary>The InternalsVisibleTo arguments of an assembly file, read from its metadata (no load).</summary>
        public static List<string> InternalsVisibleTo(string assemblyPath)
        {
            var result = new List<string>();
            using var fs = File.OpenRead(assemblyPath);
            using var pe = new PEReader(fs);
            var md = pe.GetMetadataReader();
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(h);
                string typeName;
                if (ca.Constructor.Kind == HandleKind.MemberReference)
                {
                    var mr = md.GetMemberReference((MemberReferenceHandle)ca.Constructor);
                    if (mr.Parent.Kind != HandleKind.TypeReference)
                        continue;
                    var tr = md.GetTypeReference((TypeReferenceHandle)mr.Parent);
                    typeName = md.GetString(tr.Namespace) + "." + md.GetString(tr.Name);
                }
                else
                {
                    continue;
                }

                if (typeName != "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
                    continue;
                var blob = md.GetBlobReader(ca.Value);
                if (blob.ReadUInt16() != 1)
                    throw new BadImageFormatException("custom attribute blob without prolog");
                var value = blob.ReadSerializedString();
                if (value != null)
                    result.Add(value);
            }

            return result;
        }
    }
}
