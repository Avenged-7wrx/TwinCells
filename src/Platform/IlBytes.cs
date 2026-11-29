// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The IL body bytes of a method, read from its assembly file (migration design D-M1-07; batch B2). CoopOpt decodes IL for
// logic at two sites (A1 cache-field discovery and the guard call-graph walk, port review 7.2-7.3); gate G6 forbids
// the reflection call Alpha2 used there (rule R4), so Opt (B11) calls IlBytes.Get instead: the same bytes, with the same
// metadata tokens, because they come from the very image the runtime loaded the method from. The module's file is read
// once into memory (System.Reflection.Metadata PEReader over a MemoryStream: no file handle stays open) and checked
// against the loaded module's MVID, so a file replaced after the load is refused instead of read.
//   Get(method) -> the body bytes; null when the method has no IL body (abstract, extern, runtime-implemented), as the
//                  reflection call's null body; InvalidOperationException for a method whose module has no file (a dynamic
//                  or in-memory assembly) or whose file no longer matches the loaded module.
// Thread-safe (one lock; Opt reads IL only at install). Clear() drops the cached images.
// Memory (B2 review round 1): every image read stays cached, whole, until Clear() (GameProxy.dll of DCCM 35.13.5 alone is
// about 26 MB; Opt's guard walk also reads ModCore.dll and TwinCells.dll), where the reflection call Alpha2 used kept
// nothing. So B11's Opt calls IlBytes.Clear() once its install-time IL reads are done (A1 discovery and the guard walk).
// Pure (no game type). tests/offline/platform/IlBytesTests.cs compares it with the runtime's own IL on methods of the
// framework assemblies of the test process.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace TwinCells.Platform
{
    public static class IlBytes
    {
        private sealed class Image : IDisposable
        {
            public Image(PEReader pe, Guid mvid)
            {
                Pe = pe;
                Reader = pe.GetMetadataReader();
                Mvid = mvid;
            }

            public PEReader Pe { get; }

            public MetadataReader Reader { get; }

            public Guid Mvid { get; }

            public void Dispose() => Pe.Dispose();
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Image> Images = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The IL body bytes of <paramref name="method"/> from its module file, or null when it has no body.</summary>
        public static byte[]? Get(MethodBase method)
        {
            if (method == null)
                throw new ArgumentNullException(nameof(method));
            if (method is DynamicMethod)
                throw new InvalidOperationException("IlBytes: " + Describe(method) + " is a DynamicMethod (no assembly file)");
            var module = method.Module;
            if (module.Assembly.IsDynamic)
                throw new InvalidOperationException("IlBytes: " + Describe(method) + " is in a dynamic assembly (no file)");
            var path = module.FullyQualifiedName;
            if (string.IsNullOrEmpty(module.Assembly.Location) || string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || !File.Exists(path))
                throw new InvalidOperationException("IlBytes: " + Describe(method) + " comes from an assembly without a file (loaded from bytes)");

            var token = method.MetadataToken;
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind != HandleKind.MethodDefinition)
                throw new InvalidOperationException("IlBytes: token 0x" + token.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + " of " + Describe(method) + " is no method definition");

            lock (Gate)
            {
                var image = Load(path, module.ModuleVersionId, method);
                var def = image.Reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                int rva = def.RelativeVirtualAddress;
                if (rva == 0)
                    return null;
                return image.Pe.GetMethodBody(rva).GetILBytes();
            }
        }

        /// <summary>Drops every cached module image.</summary>
        public static void Clear()
        {
            lock (Gate)
            {
                foreach (var i in Images.Values)
                    i.Dispose();
                Images.Clear();
            }
        }

        private static Image Load(string path, Guid mvid, MethodBase method)
        {
            if (Images.TryGetValue(path, out var cached))
            {
                if (cached.Mvid != mvid)
                    throw new InvalidOperationException("IlBytes: the cached image of " + Path.GetFileName(path) + " is another build than the module of " + Describe(method));
                return cached;
            }

            var bytes = File.ReadAllBytes(path);
            var pe = new PEReader(new MemoryStream(bytes, false), PEStreamOptions.PrefetchEntireImage);
            Image image;
            try
            {
                image = new Image(pe, mvid);
                var fileMvid = image.Reader.GetGuid(image.Reader.GetModuleDefinition().Mvid);
                if (fileMvid != mvid)
                    throw new InvalidOperationException("IlBytes: " + Path.GetFileName(path) + " on disk is not the loaded module of " + Describe(method) + " (MVID differs)");
            }
            catch
            {
                pe.Dispose();
                throw;
            }

            Images[path] = image;
            return image;
        }

        private static string Describe(MethodBase m) => (m.DeclaringType?.FullName ?? "?") + "::" + m.Name;
    }
}
