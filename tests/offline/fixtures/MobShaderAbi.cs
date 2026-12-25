using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using dc.hxsl;
using HaxeProxy.Runtime;
using HarmonyLib;
using Type = System.Type;

public static partial class MobDrawNative
{
    // The NativeHook, its bound original, the guard, and the transition through the x64
    // entry point are real. Only HL field storage and the stock function body are fixtures.
    private static class ShaderAbi
    {
        private static readonly Dictionary<object,nint> addresses = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<nint,object> objects = new();
        private static readonly List<byte[]> slabs = new();
        private static int used;
        private const int Size = 64;
        private const int PerSlab = 4096;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nint Link(nint cache, nint shaders);
        internal static Link? Entry;
        internal static Link? Bare;
        internal static Exception? Fault;

        internal static nint Address(object? obj)
        {
            if (obj == null) return 0;
            if (addresses.TryGetValue(obj, out var address)) return address;
            if (used % PerSlab == 0) slabs.Add(GC.AllocateArray<byte>(Size * PerSlab, pinned: true));
            address = Marshal.UnsafeAddrOfPinnedArrayElement(slabs[^1], Size * (used++ % PerSlab));
            addresses.Add(obj,address);
            objects.Add(address,obj);
            return address;
        }

        // A second managed wrapper of the same native object.
        internal static T Rewrap<T>(T original) where T : class
        {
            var copy=(T)RuntimeHelpers.GetUninitializedObject(original.GetType());
            nint address=Address(original);
            addresses.Add(copy,address);
            objects[address]=copy;
            return copy;
        }

        internal static int Offset(Type t, string name)
        {
            if (typeof(ShaderList).IsAssignableFrom(t)) return name switch { "s" => 8, "next" => 16, _ => 0 };
            if (typeof(ShaderInstance).IsAssignableFrom(t) && name == "id") return 8;
            if (typeof(Shader).IsAssignableFrom(t)) return name switch { "shader" => 16, "instance" => 24, "priority" => 8, "constBits" => 32, _ => 0 };
            if (t == typeof(dc._Main) && name == "ME" || t == typeof(dc.h3d._Engine_) && name == "CURRENT" ||
                typeof(dc.hxd.App).IsAssignableFrom(t) && name == "s2d") return 8;
            if (typeof(dc.libs.Process).IsAssignableFrom(t))
                return name switch { "root" => 8, "isLoading" => 16, "mask" => 24, "loading" => 32, _ => 0 };
            if (typeof(dc.h2d.Object).IsAssignableFrom(t))
                return name switch { "parent" => 8, "visible" => 16, "alpha" => 24, "loadingFlow" => 32, "bgMask" => 40, _ => 0 };
            if (t == typeof(dc.h3d.Engine)) return name switch { "lastTime" => 8, "ready" => 16, _ => 0 };
            return 0;
        }
        public static T? GetRef<T>(object obj, int offset) where T : class =>
            objects.GetValueOrDefault(Marshal.ReadIntPtr(Address(obj),offset)) as T;
        public static void SetRef<T>(object obj, T? value, int offset) where T : class =>
            Marshal.WriteIntPtr(Address(obj),offset,Address(value));
        public static int GetInt(object obj, int offset) => Marshal.ReadInt32(Address(obj),offset);
        public static void SetInt(object obj, int value, int offset) => Marshal.WriteInt32(Address(obj),offset,value);
        public static bool GetBool(object obj,int offset) => Marshal.ReadByte(Address(obj),offset)!=0;
        public static void SetBool(object obj,bool value,int offset) => Marshal.WriteByte(Address(obj),offset,(byte)(value ? 1 : 0));
        public static double GetDouble(object obj,int offset) => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(Address(obj),offset));
        public static void SetDouble(object obj,double value,int offset) => Marshal.WriteInt64(Address(obj),offset,BitConverter.DoubleToInt64Bits(value));
        public static bool Sample(string __0,ref HaxeProxyBase __result)
        {
            __result=__0 switch { "Main"=> MainInstance, "ui.Loading"=>MainInstance.loading, _=>throw new Exception(__0) };
            return false;
        }

        public static bool GetPointer(HaxeProxyBase __instance, ref nint __result)
        { __result=Address(__instance); return false; }
        public static bool GetOffset(HaxeProxyBase __0,string __1,ref int __result)
        {
            __result=Offset(__0.GetType(),__1);
            if (__result==0) throw new InvalidOperationException(__1);
            return false;
        }
        private static nint entryAddress;
        internal static nint Library;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void SetStock(nint address);
        internal static SetStock? SetResident;
        internal static int EntryLookups;
        public static bool GetEntry(ref nint __result) { EntryLookups++; __result=entryAddress; return false; }
        [UnmanagedCallersOnly(CallConvs = new[]{typeof(CallConvCdecl)})]
        private static nint StockEntry(nint cache, nint shaders)
        {
            try { return Address(LinkOriginal((Cache)objects[cache],(ShaderList)objects[shaders])); }
            catch(Exception e) { Fault=e; return 0; }
        }
        internal static RuntimeShader Invoke(Cache cache, ShaderList chain)
        {
            var result=Entry!(Address(cache),Address(chain));
            if (Fault != null) throw new InvalidOperationException("stock entry",Fault);
            return (RuntimeShader)objects[result];
        }
        internal static void Install(Type type)
        {
            Library=NativeLibrary.Load(Environment.GetEnvironmentVariable("TC_TEST_SHADER_ENTRY")!);
            entryAddress=NativeLibrary.GetExport(Library,"link_shader");
            var set=Marshal.GetDelegateForFunctionPointer<SetStock>(NativeLibrary.GetExport(Library,"set_stock"));
            set(typeof(ShaderAbi).GetMethod(nameof(StockEntry),Any)!.MethodHandle.GetFunctionPointer());
            foreach(var pair in new[]{(typeof(HaxeProxyBase).GetMethod("get_HashlinkPointer")!,nameof(GetPointer)),
                (type.GetMethod("Offset",Any)!,nameof(GetOffset)),(type.GetMethod("LinkEntry",Any)!,nameof(GetEntry))})
                patches.Patch(pair.Item1, new HarmonyMethod(typeof(ShaderAbi).GetMethod(pair.Item2)!));
            if(type.GetMethod("LayoutSample",Any) is { } sample)
                patches.Patch(sample,new HarmonyMethod(typeof(ShaderAbi).GetMethod(nameof(Sample))!));
            Entry=Marshal.GetDelegateForFunctionPointer<Link>(entryAddress);
            Bare=Marshal.GetDelegateForFunctionPointer<Link>(NativeLibrary.GetExport(Library,"stock_shader"));
            SetResident=Marshal.GetDelegateForFunctionPointer<SetStock>(NativeLibrary.GetExport(Library,"set_resident"));
        }
    }

    private static readonly Type? materialCache = Sync.GetNestedType("ClientMobDraw",Any)?.GetNestedType("MaterialCache",Any);
    private static bool TypedAdapter => materialCache?.GetMethod("LinkEntry",Any)!=null;
    public static void CloseShaderEntry()
    {
        if (ShaderAbi.Library==0) return;
        (materialCache!.GetField("adapter",Any)!.GetValue(null) as IDisposable)?.Dispose();
        NativeLibrary.Free(ShaderAbi.Library);
    }

    public static void MeasureFirstRenderLink(bool glowing)
    {
        Install();
        if (NativeLinks != 1) throw new Exception("Expected exactly one resident stock hit during hidden hook installation");
        var chain = Chain(glowing
            ? List(typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted), typeof(dc.shader.GlowKey))
            : List(typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted)));
        var resident = Blank<RuntimeShader>();
        Register(Stock, resident, chain);
        nint cache = ShaderAbi.Address(Stock), list = ShaderAbi.Address(chain), expected = ShaderAbi.Address(resident);
        ShaderAbi.SetResident!(expected);
        if (ShaderAbi.Bare!(cache,list)!=expected) throw new Exception("Cold control failed");
        var call = ShaderAbi.Entry!;
        _ = Stopwatch.GetTimestamp();
        _ = GC.GetAllocatedBytesForCurrentThread();
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        nint actual = call(cache,list);
        long elapsed = Stopwatch.GetTimestamp()-start, bytes = GC.GetAllocatedBytesForCurrentThread()-before;
        Console.WriteLine(FormattableString.Invariant($"FIRST-RENDER-LINK material={(glowing?"GlowKey":"ordinary")} bytes={bytes} ns={elapsed*1e9/Stopwatch.Frequency:F0} hiddenStockHits=1 nativeLeaf=true"));
        if(actual!=expected || bytes!=0) throw new Exception("First render link returned the wrong program or allocated");
    }

    internal static void MeasureAdapter()
    {
        if (ShaderAbi.Entry==null) return;
        const int count=4096, samples=11;
        nint cache=ShaderAbi.Address(Stock);
        foreach (bool glowing in new[]{false,true})
        foreach (bool cold in new[]{false,true})
        {
            var tail=glowing ? List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted),typeof(dc.shader.GlowKey))
                : List(typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted));
            var resident=Blank<RuntimeShader>();
            var same=Chain(tail);
            Register(Stock,resident,same);
            nint expected=ShaderAbi.Address(resident), warm=ShaderAbi.Address(same);
            var calls=new nint[count];
            var ns=new double[samples];
            long totalBytes=0;
            for(int sample=-2;sample<samples;sample++)
            {
                for(int i=0;i<count;i++) calls[i]=cold ? ShaderAbi.Address(Chain(tail)) : warm;
                long allocated=GC.GetAllocatedBytesForCurrentThread();
                long start=Stopwatch.GetTimestamp();
                int links=NativeLinks;
                for(int i=0;i<count;i++)
                    if (ShaderAbi.Entry(cache,calls[i])!=expected) throw new Exception("native return pointer");
                long ticks=Stopwatch.GetTimestamp()-start, bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                if (NativeLinks-links!=count) throw new Exception("native trampoline not reached");
                if(sample>=0) {ns[sample]=ticks*1e9/Stopwatch.Frequency/count; totalBytes+=bytes;}
            }
            Array.Sort(ns);
            Console.WriteLine(FormattableString.Invariant($"ADAPTER {(glowing?"GlowKey":"ordinary")} {(cold?"cold":"warm")} ns/link={ns[samples/2]:F1} B/link={(double)totalBytes/(samples*count):F3} calls={samples*count} noCorrection=true"));
            if(totalBytes!=0) throw new Exception($"adapter allocated {totalBytes} bytes");
            ShaderAbi.SetResident!(expected);
            try
            {
                var bareTimes=new double[samples];
                for(int sample=-2;sample<samples;sample++)
                {
                    for(int i=0;i<count;i++) calls[i]=cold ? ShaderAbi.Address(Chain(tail)) : warm;
                    double Time(ShaderAbi.Link call)
                    {
                        long allocated=GC.GetAllocatedBytesForCurrentThread(), start=Stopwatch.GetTimestamp();
                        for(int i=0;i<count;i++)
                            if(call(cache,calls[i])!=expected) throw new Exception("native leaf");
                        long ticks=Stopwatch.GetTimestamp()-start;
                        if(GC.GetAllocatedBytesForCurrentThread()!=allocated) throw new Exception("native adapter allocated");
                        return ticks*1e9/Stopwatch.Frequency/count;
                    }
                    double hooked=Time(ShaderAbi.Entry),bare=Time(ShaderAbi.Bare!);
                    if(sample>=0){ns[sample]=hooked;bareTimes[sample]=bare;}
                }
                Array.Sort(ns); Array.Sort(bareTimes);
                Console.WriteLine(FormattableString.Invariant($"NATIVE-ADAPTER {(glowing?"GlowKey":"ordinary")} {(cold?"cold":"warm")} hookedNs={ns[samples/2]:F1} bareNs={bareTimes[samples/2]:F1} B/link=0 calls={samples*count}"));
            }
            finally {ShaderAbi.SetResident(0);}
        }
    }
}
