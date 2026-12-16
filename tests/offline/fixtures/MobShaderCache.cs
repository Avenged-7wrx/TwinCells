using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Type = System.Type;
using System.Runtime.CompilerServices;
using dc.hxsl;
using dc.haxe.ds;
using dc.hl.types;

public static partial class MobDrawNative
{
    internal static bool BootOnly => materialCache?.GetMethod("AtLoadBoundary",Any) != null;
    internal static bool Deferred => Sync.GetMethod("PrepareClientTransition",Any) != null;
    internal static bool SoloBoot;
    internal static bool JoinInPlay;
    internal static int CoveredPresents;
    private static readonly dc._Boot bootClass = Blank<dc._Boot>();
    public static bool GetBootClass(ref dc._Boot __result) { __result=bootClass; return false; }
    internal static readonly CacheFile Stock = Blank<CacheFile>();
    private static readonly Shader pass = Blank<Shader>();
    private static Shader activePass = pass;
    private static readonly List<Hashlink.Virtuals.virtual_shader_vars_> passEntries = new();
    private static readonly Dictionary<string,Shader> passes = new();
    private static readonly Dictionary<(string,int),ShaderInstance> variants = new();
    internal static string[] KeyRows = Array.Empty<string>();
    internal sealed record ShaderCase(string Pass, int Bits, ShaderList? Tail, bool Eligible)
    {
        public override string ToString() => $"{Pass}/{Bits} {Tail?.s.GetType().Name}";
    }
    internal static readonly List<ShaderCase> Catalog = new();
    private static readonly Dictionary<Type, Shader> stockEffects = new();
    private static readonly ConditionalWeakTable<IntMap, Dictionary<int,object>> maps = new();
    private static readonly ConditionalWeakTable<dc.String, Name> names = new();
    private sealed record Name(string Value);
    private static int nextShaderId;
    private static class SourceClass<T> where T : class
    {
        private static readonly T value = Blank<T>();
        public static bool Get(ref T __result) { __result = value; return false; }
    }
    private static readonly Dictionary<dc.String,Type> sourceTypes = new();
    private static readonly Dictionary<SharedShader,Type> privateSources = new();
    public static bool NewShared(SharedShader __instance, dc.String __0)
    {
        __instance.instanceCache = Blank<IntMap>();
        if (__0 != null && sourceTypes.TryGetValue(__0,out var type)) privateSources.Add(__instance,type);
        return false;
    }
    public static bool MakeInstance(SharedShader __instance, int __0, ref ShaderInstance __result)
    {
        __result = NewInstance();
        maps.GetOrCreateValue(__instance.instanceCache)[__0] = __result;
        return false;
    }
    private static ShaderInstance NewInstance()
    {
        var instance = Blank<ShaderInstance>();
        instance.id = ++nextShaderId;
        return instance;
    }
    private static readonly dc.hxsl._Cache cacheClass = Blank<dc.hxsl._Cache>();
    private static readonly dc.h3d._Engine_ engineClass = Blank<dc.h3d._Engine_>();
    private static readonly dc.hxd._Window windowClass = Blank<dc.hxd._Window>();
    private static readonly dc.h3d.impl.GlDriver driver = Blank<dc.h3d.impl.GlDriver>();
    private static readonly ArrayObj outputs = Blank<ArrayObj>();
    private static readonly Hashlink.Virtuals.virtual_shader_vars_ output = Blank<Hashlink.Virtuals.virtual_shader_vars_>();
    private static readonly Shader basis = Blank<dc.shader.Base2d>();
    private static Hook_Cache.hook_link? select;
    internal static int ColdRequests, Compiles, GpuPrepares, NativeLinks;
    internal static Action? OnPrivateCompile;
    internal static bool ModelFallback;
    internal static bool FailGpu;
    internal static int Restores;
    private static readonly dc.h3d.impl._GlDriver.CompiledProgram priorProgram = Blank<dc.h3d.impl._GlDriver.CompiledProgram>();
    internal static bool DriverRestored => ReferenceEquals(driver.curShader,priorProgram);
    private const int PriorId = 987654;
    internal static ShaderInstance OtherInstance() => NewInstance();
    internal static bool CacheEnabled => select != null || (TypedAdapter && ShaderAbi.EntryLookups!=0 && materialCache!.GetField("adapter",Any)!.GetValue(null)!=null);
    internal static readonly dc.Boot BootInstance = Blank<dc.Boot>();
    internal static readonly dc.Main MainInstance = Blank<dc.Main>();
    private static readonly dc._Main mainClass = Blank<dc._Main>();
    private static readonly dc.h2d.Scene scene = Blank<dc.h2d.Scene>();
    public static bool MainClass(ref dc._Main __result) { __result=mainClass; return false; }
    internal static int SceneWalks;
    public static bool MaskScene(ref dc.h2d.Scene __result) { SceneWalks++; __result=scene; return false; }
    internal static bool CadenceRun;
    internal static bool SkipCatalog;
    internal static int BootCompiles, BootPrograms, HookFrames;
    private static double bootMs;
    private static dc.Hook_Boot.hook_forceRender? loadingHook;

    // Present through the installed production callback. The scene clock advances by
    // 41 ms; optional busy time is spent in the original, never passed to admission.
    internal static double PrepareCache(double busyMs = 0, bool advance = true)
    {
        if (BootOnly) { if (advance) engineClass.CURRENT.lastTime += .041; return 0; }
        if (loadingHook == null)
        {
            if (TypedAdapter && advance) engineClass.CURRENT.lastTime += .005;
            Sync.GetMethod("PrepareMobShaders",Any)!.Invoke(null, TypedAdapter ? new object[]{BootInstance,1d} : null);
            return 0;
        }
        var engine = engineClass.CURRENT;
        double originalMs = 0;
        void Present(dc.Boot _)
        {
            long start = Stopwatch.GetTimestamp();
            if (busyMs > 0) Busy(busyMs);
            if (advance) engine.lastTime += .041;
            originalMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        long enter = Stopwatch.GetTimestamp();
        loadingHook(Present,BootInstance);
        HookFrames++;
        return Stopwatch.GetElapsedTime(enter).TotalMilliseconds - originalMs;
    }

    private static void Busy(double ms)
    {
        long end = Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000);
        while (Stopwatch.GetTimestamp() < end) Thread.SpinWait(32);
    }

    internal static double WaitForLoadingFrame(Stopwatch timer, double previous)
    {
        double target=previous+41;
        double remaining=target-timer.Elapsed.TotalMilliseconds;
        // Leave one Windows scheduler tick for the stopwatch wait. Keep the wait
        // outside the measured production hook, even after an overslept frame.
        if (remaining>18) Thread.Sleep((int)remaining-17);
        Busy(Math.Max(0,target-timer.Elapsed.TotalMilliseconds));
        return timer.Elapsed.TotalMilliseconds;
    }

    internal static void FinishPreload()
    {
        if (BootOnly) return;
        int frames=0;
        var samples = new List<double>();
        var timer = Stopwatch.StartNew();
        double previousFrame = 0, shortestInterval = double.MaxValue;
        bool measure = CadenceRun && BootPrograms == 1 && GpuPrepares == BootPrograms;
        do {
            if (measure)
            {
                double stamp=WaitForLoadingFrame(timer,previousFrame);
                shortestInterval=Math.Min(shortestInterval,stamp-previousFrame);
                previousFrame=stamp;
            }
            int gpu=GpuPrepares;
            samples.Add(PrepareCache(measure ? 2 : 0));
            if (GpuPrepares-gpu>1 || ++frames>2048) throw new Exception("ordinary prelink slice exhausted");
            if (!TypedAdapter) break;
            gpu=GpuPrepares;
            if (!measure) PrepareCache(0,false);
            if (GpuPrepares!=gpu) throw new Exception("second link on same loading frame");
        } while (loadingHook == null ? materialCache!.GetField("preload",Any)!.GetValue(null)!=null :
            (int)materialCache!.GetField("catalogDone",Any)!.GetValue(null)! == 0);
        if (measure)
        {
            double elapsed = timer.Elapsed.TotalMilliseconds;
            Console.WriteLine("WORK-SAMPLES ms=" + string.Join(",",samples.Select(t => t.ToString("F4",System.Globalization.CultureInfo.InvariantCulture))));
            samples.Sort();
            long step=(long)materialCache!.GetField("maxCompileTicks",Any)!.GetValue(null)!;
            Console.WriteLine(FormattableString.Invariant($"CADENCE-CATALOG shipped={Catalog.Count} linked={GpuPrepares} cadenceMs=41 presented={frames} elapsedMs={elapsed:F3} minIntervalMs={shortestInterval:F3} pacedMs={frames*41} longestPrivateStepMs={step*1000d/Stopwatch.Frequency:F4} p50Ms={samples[(frames-1)/2]:F4} p99Ms={samples[(int)Math.Ceiling(.99*frames)-1]:F4} maxMs={samples[^1]:F4} bootMs={bootMs:F3} bootHxSL={BootCompiles} bootGL={BootPrograms} HxSL=stub GL=stub hook=production"));
        }
    }
    internal static void PrintPreload()
    {
        long Stat(string name)=>(long)materialCache!.GetField(name,Any)!.GetValue(null)!;
        double Ms(string name)=>Stat(name)*1000d/System.Diagnostics.Stopwatch.Frequency;
        Console.WriteLine(FormattableString.Invariant($"PRELOAD calls={Compiles} slices={Stat("loadSlices")} firstMs={Ms("firstLoadTicks"):F3} totalMs={Ms("loadTicks"):F3} maxSliceMs={Ms("maxLoadTicks"):F3} meanPrivateMs={Ms("compileTicks")/Compiles:F3} maxPrivateMs={Ms("maxCompileTicks"):F3} HxSL=stub GL=stub"));
    }
    private static void InstallLoading()
    {
        FieldsOn(typeof(dc._Main),"ME");
        if (BootOnly)
        {
            FieldsOn(typeof(dc._Boot),"ME isInForceRender");
            Replace(typeof(dc.Boot),"get_Class",nameof(GetBootClass));
            bootClass.ME = BootInstance;
        }
        FieldsOn(typeof(dc.Main),"isLoading loading mask curProcess");
        if (Deferred)
        {
            Replace(typeof(dc.Boot),"forceRender",nameof(PresentLoading));
            Replace(typeof(dc.hxd.Window),"get_Class",nameof(GetWindowClass));
            FieldsOn(typeof(dc.hxd._Window),"inst");
            FieldsOn(typeof(dc.hxd.Window),"window");
            FieldsOn(typeof(dc.sdl.Window),"lastFrame");
            windowClass.inst = Blank<dc.hxd.Window>();
            windowClass.inst.window = Blank<dc.sdl.Window>();
        }
        MainInstance.curProcess=Blank<dc.pr.Game>();
        FieldsOn(typeof(dc.libs.Process),"root");
        FieldsOn(typeof(dc.ui.Loading),"loadingFlow bgMask");
        FieldsOn(typeof(dc.h2d.Object),"alpha");
        FieldsOn(typeof(dc.h2d.Scene),"ctx");
        FieldsOn(typeof(dc.h2d.RenderContext),"baseShader");
        FieldsOn(typeof(dc.hxd.App),"s2d");
        Replace(typeof(dc.Main),"get_Class",nameof(MainClass));
        Replace(typeof(dc.h2d.Object),"getScene",nameof(MaskScene));
        mainClass.ME=MainInstance;
        MainInstance.isLoading=true;
        MainInstance.mask=Blank<dc.h2d.Object>();
        MainInstance.mask.visible=true;
        MainInstance.mask.alpha=1;
        MainInstance.root=Blank<dc.h2d.Layers>();
        MainInstance.mask.parent=MainInstance.root;
        MainInstance.root.parent=scene;
        MainInstance.root.visible=scene.visible=true;
        MainInstance.root.alpha=scene.alpha=1;
        MainInstance.loading=Blank<dc.ui.Loading>();
        MainInstance.loading.parent=MainInstance.mask;
        MainInstance.loading.alpha=1; MainInstance.loading.visible=true;
        MainInstance.loading.bgMask=Blank<dc.h2d.Graphics>();
        MainInstance.loading.bgMask.parent=MainInstance.loading;
        MainInstance.loading.bgMask.alpha=1; MainInstance.loading.bgMask.visible=true;
        MainInstance.loading.loadingFlow=Blank<dc.h2d.Flow>();
        MainInstance.loading.loadingFlow.visible=true;
        BootInstance.s2d=scene;
        scene.ctx=Blank<dc.h2d.RenderContext>();
        scene.ctx.baseShader=(dc.shader.Base2d)basis;
        ShaderAbi.Install(materialCache!);
    }

    internal static void InstallCache()
    {
        FieldsOn(typeof(Cache), "linkCache constsToGlobal");
        FieldsOn(typeof(CacheFile), "linkers");
        FieldsOn(typeof(SearchMap), "next linked");
        FieldsOn(typeof(ShaderInstance), "id");
        FieldsOn(typeof(RuntimeShader), "id vertex fragment spec signature globals");
        FieldsOn(typeof(dc.h3d.impl._GlDriver.CompiledProgram), "p");
        FieldsOn(typeof(SharedShader), "data");
        FieldsOn(typeof(Hashlink.Virtuals.virtual_funs_name_vars_), "name");
        Replace(typeof(HaxeProxy.Runtime.HaxeProxyBase), "ToString", nameof(ShaderName));
        StubConstructor(typeof(RuntimeShader), nameof(NewRuntime));
        FieldsOn(typeof(Shader), "shader");
        FieldsOn(typeof(SharedShader), "instanceCache");
        var stageTypes = new HashSet<Type>();
        if (BootOnly)
            foreach (var row in KeyRows.Where(r => r.Length != 0 && r[0] != '#'))
                foreach (var spec in row.Split('\t')[1].Split(','))
                    if (spec != "-" && typeof(Shader).Assembly.GetType("dc." + spec[..spec.IndexOf('[')].Replace("s.","shader.")) is { } stage)
                        stageTypes.Add(stage);
        foreach (var t in new[] {typeof(dc.shader.Base2d),typeof(dc.shader.NormalMap),typeof(dc.shader.DirLighted),typeof(dc.shader.Outline),typeof(dc.shader.DefLighted),typeof(dc.shader.GlowKey),typeof(dc.shader.ColorMap),typeof(dc.h3d.shader.ColorMatrix)}.Concat(stageTypes).Distinct())
        {
            var getter = t.GetMethod("get_Class", System.Reflection.BindingFlags.DeclaredOnly | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
            FieldsOn(getter.ReturnType,"SRC _SHADER");
            patches.Patch(getter, new HarmonyLib.HarmonyMethod(typeof(SourceClass<>).MakeGenericType(getter.ReturnType).GetMethod("Get")!));
            var src=Blank<dc.String>();
            getter.ReturnType.GetProperty("SRC")!.SetValue(getter.Invoke(null,null),src);
            sourceTypes.Add(src,t);
        }
        Replace(typeof(SharedShader), "makeInstance", nameof(MakeInstance));
        FieldsOn(typeof(ArrayBase), "length");
        FieldsOn(typeof(dc.h3d._Engine_), "CURRENT");
        FieldsOn(typeof(dc.h3d.Engine), "driver lastTime ready");
        FieldsOn(typeof(dc.h3d.impl.GlDriver), "curShader programs");
        FieldsOn(typeof(Hashlink.Virtuals.virtual_hasNext_next_<HaxeProxy.Runtime.HlFunc<int>>), "hasNext next");
        FieldsOn(typeof(dc.hxsl._Cache), "INST");
        FieldsOn(typeof(Hashlink.Virtuals.virtual_shader_vars_), "shader");
        Replace(typeof(Cache), "get_Class", nameof(GetCacheClass));
        Replace(typeof(dc.h3d.Engine), "get_Class", nameof(GetEngineClass));
        Replace(typeof(ArrayObj), "getDyn", nameof(ReadOutput));
        Replace(typeof(CacheFile), "resolveShader", nameof(ResolveShader));
        Replace(typeof(IntMap), "get", nameof(Lookup));
        // The native IntMap.keys proxy returns a generated pair of HL closures. Supply
        // the iterator and its two external field reads from the offline VM model.
        var prepare = materialCache?.GetMethod(TypedAdapter ? "CurrentProgram" : "Prepare",Any);
        Replace(typeof(Shader), "updateConstantsFinal", nameof(Skip));
        Replace(typeof(Cache), "link", nameof(Link));
        if (TypedAdapter)
        {
            InstallLoading();
            Replace(typeof(Cache), "compileRuntimeShader", nameof(PrivateCompile));
        }
        Replace(typeof(CacheFile), "addToCache", nameof(Register));
        Replace(typeof(dc.h3d.impl.Driver), "selectShader", nameof(DriverSelect));
        Replace(typeof(dc.h3d.impl.GlDriver), "selectShader", nameof(DriverSelect));
        if (Deferred) Replace(typeof(dc.h3d.impl.Hook_GlDriver), "add_selectShader", nameof(ObserveDriver));
        Replace(typeof(Hook_Cache), "add_link", nameof(Subscribe));
        StubConstructor(typeof(Cache), nameof(Skip));

        cacheClass.INST = Stock;
        engineClass.CURRENT = Blank<dc.h3d.Engine>();
        engineClass.CURRENT.driver = driver;
        driver.programs = Blank<IntMap>();
        driver.curShader = TypedAdapter || KeyRows.Length != 0 ? priorProgram : null;
        priorProgram.p=PriorId;
        maps.GetOrCreateValue(driver.programs)[PriorId] = priorProgram;
        maps.GetOrCreateValue(driver.programs)[0] = priorProgram;
        Stock.linkCache = Blank<SearchMap>();
        Stock.linkers = outputs;
        output.shader = pass;
        pass.instance = NewInstance();
        if (!CadenceRun) passEntries.Add(output);
        if (BootOnly)
        {
            passes["ad70e08c"]=activePass=pass;
            pass.shader=Blank<SharedShader>();
            pass.shader.data=Blank<Hashlink.Virtuals.virtual_funs_name_vars_>();
            var label=Blank<dc.String>();
            names.Add(label,new Name("shaderLinker_ad70e08c"));
            pass.shader.data.name=label;
            if (CadenceRun) passEntries.Add(output);
        }
        Seed(basis);
        if (BootOnly)
        {
            basis.constBits=7;
            maps.GetOrCreateValue(basis.shader.instanceCache)[7]=basis.instance=NewInstance();
        }
        basis.priority=100;
        foreach (var t in new[] {typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted), typeof(dc.shader.Outline), typeof(dc.shader.DefLighted)})
        {
            var effect = (Shader)RuntimeHelpers.GetUninitializedObject(t);
            Seed(effect);
            effect.priority = t == typeof(dc.shader.Outline) ? -1 : t == typeof(dc.shader.NormalMap) ? 10 :
                t == typeof(dc.shader.DirLighted) ? 25 : 20;
        }
        foreach (var tail in new ShaderList?[] { null, List(typeof(dc.shader.NormalMap)),
            List(typeof(dc.shader.NormalMap), typeof(dc.shader.DirLighted)), List(typeof(dc.shader.DirLighted)), List(typeof(dc.shader.Outline)) })
            Register(Stock, Blank<RuntimeShader>(), Chain(tail));
        if (BootOnly) Register(Stock,Blank<RuntimeShader>(),Chain(List(typeof(dc.shader.Outline),typeof(dc.shader.DirLighted))));
        foreach (var line in KeyRows)
        {
            if (line.StartsWith("#",StringComparison.Ordinal) || line.Length == 0) continue;
            var cells = line.Split('\t');
            var specs = cells[1] == "-" ? Array.Empty<string>() : cells[1].Split(',');
            ShaderList? tail = null;
            for (int k = specs.Length-1; k >= 0; k--)
            {
                var name = specs[k]; int open = name.IndexOf('[');
                string typeName = "dc." + name[..open].Replace("s.","shader.");
                var type = typeof(Shader).Assembly.GetType(typeName);
                var s = List(type ?? typeof(Shader))!.s;
                int bits = int.Parse(name[(open+1)..^1]);
                if (!variants.TryGetValue((typeName,bits),out var value))
                    variants[(typeName,bits)] = value = bits == 0 && type != null ? s.instance : NewInstance();
                s.instance = value; s.constBits = bits;
                if (BootOnly) maps.GetOrCreateValue(s.shader.instanceCache)[bits]=value;
                tail = new ShaderList(s,tail);
            }
            foreach (var context in cells[0].Split(','))
            {
                var p = context.Split('/'); int bits = int.Parse(p[1]);
                if (!passes.TryGetValue(p[0],out activePass))
                {
                    passes[p[0]] = activePass = Blank<Shader>(); activePass.instance = NewInstance();
                    activePass.shader=Blank<SharedShader>();
                    activePass.shader.data=Blank<Hashlink.Virtuals.virtual_funs_name_vars_>();
                    var name=Blank<dc.String>();
                    names.Add(name,new Name("shaderLinker_"+p[0]));
                    activePass.shader.data.name=name;
                    var entry = Blank<Hashlink.Virtuals.virtual_shader_vars_>(); entry.shader = activePass;
                    passEntries.Add(entry);
                }
                var bases = maps.GetOrCreateValue(basis.shader.instanceCache);
                if (!bases.ContainsKey(bits)) bases[bits] = NewInstance();
                basis.instance = (ShaderInstance)bases[bits]; basis.constBits = bits;
                Register(Stock,Blank<RuntimeShader>(),Chain(tail));
                var ordinary = specs.SkipWhile(s=>s=="s.Outline[0]").ToArray();
                bool eligible = specs.Length-ordinary.Length<=1 && string.Join(",",ordinary) is
                    "" or "s.NormalMap[0]" or "s.DirLighted[0]" or "s.NormalMap[0],s.DirLighted[0]"
                    or "s.DefLighted[0]" or "s.NormalMap[0],s.DefLighted[0]";
                Catalog.Add(new(p[0],bits,tail,eligible));
            }
        }
        outputs.length = passEntries.Count;
        var bootHook=Sync.GetMethod("BeforeMain",Any);
        // int7 has no startup shader hook. It enters PrepareMobShaders only from
        // the client branch of entitiesPostCreate. Exercise its stock solo renderer.
        if (SoloBoot && !TypedAdapter) { Use(null); return; }
        var entryPoint=bootHook ?? Sync.GetMethod("PrepareClientTransition",Any) ?? Sync.GetMethod("PrepareMobShaders",Any);
        if (entryPoint!=null)
        {
            // Install this last so the JIT sees all the modeled native property accessors.
            if (TypedAdapter || KeyRows.Length!=0) patches.Patch(prepare!,transpiler:new HarmonyLib.HarmonyMethod(typeof(MobDrawNative),nameof(MapKeysCall)));
            if (TypedAdapter)
            {
                var main=MainInstance;
                if (bootHook != null)
                {
                    engineClass.CURRENT.ready = true;
                    if (!SoloBoot) MobDrawChecks.EnableLoadingClient();
                    loadingHook=Sync.GetMethod("LoadingRender",Any)?.CreateDelegate<dc.Hook_Boot.hook_forceRender>();
                    if (BootOnly && loadingHook != null) throw new Exception("forceRender still has a shader callback");
                    if (!CadenceRun) PrepareCache();
                    if (CacheEnabled || Compiles!=0 || GpuPrepares!=0) throw new Exception("cold setup escaped into first presentation");
                    var startup=bootHook.CreateDelegate<Action<dc.Hook_Boot.orig_endInit,dc.Boot>>();
                    mainClass.ME = null!;
                    long start=Stopwatch.GetTimestamp();
                    startup(_ => {
                        if (!CacheEnabled || GpuPrepares < 1 || (!BootOnly && GpuPrepares != 1))
                            throw new Exception("boot setup straddled Main construction");
                        mainClass.ME = main;
                    }, BootInstance);
                    bootMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    BootCompiles=Compiles; BootPrograms=GpuPrepares;
                    if (BootOnly) Console.WriteLine(FormattableString.Invariant($"BOOT ms={bootMs:F3} HxSL={BootCompiles} GL={BootPrograms} beforeMain=true draws={HookFrames} HxSLBackend=fixture GLBackend=fixture"));
                    int warmHits=NativeLinks;
                    startup(_=>{},BootInstance);
                    if (Compiles!=BootCompiles || NativeLinks!=warmHits || warmHits!=1) throw new Exception("boot setup repeated");
                }
                if (Deferred)
                {
                    engineClass.CURRENT.ready=true;
                    if (!SoloBoot) MobDrawChecks.EnableLoadingClient();
                    var process=main.curProcess;
                    main.curProcess=null!;
                    Transition();
                    main.curProcess=process;
                    BootCompiles=Compiles; BootPrograms=GpuPrepares;
                    if (BootCompiles!=0 || BootPrograms!=0 || CacheEnabled) throw new Exception("shader setup before first UI");
                    // A client that joins in play, or sees only a partially covered menu,
                    // must not open the catalog from its first request or stats timer.
                    main.isLoading=false;
                    Transition();
                    Sync.GetMethod("ReportMobShaderWindow",Any)!.Invoke(null,new object[]{"cold-ui"});
                    main.isLoading=true;
                    int rows=((Array)materialCache!.GetField("catalog",Any)!.GetValue(null)!).Length;
                    if (rows!=0) throw new Exception("catalog parsed before a covered client load");
                    Console.WriteLine("BOOT firstUIHxSL=0 firstUIGL=0 catalogRows=0 linkAdapter=false");
                    if (!SoloBoot && !JoinInPlay)
                    {
                        long firstStart=Stopwatch.GetTimestamp();
                        Transition();
                        Console.WriteLine(FormattableString.Invariant($"LOAD firstCoveredMs={Stopwatch.GetElapsedTime(firstStart).TotalMilliseconds:F3} HxSL={Compiles} GL={GpuPrepares} presents={CoveredPresents}"));
                        // Warm movement/ordering fixtures also use smaller stock inventories.
                        // First-visit controls retain the single transition above.
                        if (!SkipCatalog)
                        {
                            var slots=(System.Collections.IList)materialCache.GetField("slots",Any)!.GetValue(null)!;
                            var type=slots[0]!.GetType();
                            var resolved=type.GetField("Resolved",Any)!;
                            var material=type.GetField("Material",Any)!;
                            var ready=type.GetField("Ready",Any)!;
                            bool Unsettled()=>slots.Cast<object>().Any(s=>!(bool)resolved.GetValue(s)! ||
                                material.GetValue(s)!=null && ready.GetValue(s)==null);
                            for(int visit=0; visit<12 && Unsettled(); visit++) Transition();
                            if(Unsettled()) throw new Exception("covered fixture inventory did not settle");
                        }
                    }
                }
                if (!CadenceRun)
                {
                    int cpu=Compiles, gpu=GpuPrepares;
                    main.isLoading=false; PrepareCache(); main.isLoading=true;
                    main.mask.alpha=.75; PrepareCache(); main.mask.alpha=1;
                    main.mask.visible=false; PrepareCache(); main.mask.visible=true;
                    main.loading.loadingFlow.visible=false; PrepareCache(); main.loading.loadingFlow.visible=true;
                    if (Compiles!=cpu || GpuPrepares!=gpu) throw new Exception("prepared without opaque loading cover");
                    if (loadingHook != null)
                    {
                        long admitted=(long)materialCache!.GetField("admittedFrames",Any)!.GetValue(null)!;
                        for (int i=0;i<12;i++) PrepareCache(10);
                        if (Compiles!=cpu || GpuPrepares!=gpu || (long)materialCache.GetField("admittedFrames",Any)!.GetValue(null)!=admitted)
                            throw new Exception("catalog started on an over-budget render");
                        Console.WriteLine($"CADENCE-CONTROLS coldLoadingSetup=0 bootRuns=1 bootStockHits={NativeLinks} busyFrames=12 busyAdmissions=0 translucentStarts=0");
                    }
                }
            }
            if (!SkipCatalog) FinishPreload();
            if (!SoloBoot && !JoinInPlay && (!CacheEnabled || GpuPrepares==0)) throw new InvalidOperationException("load fixture did not prepare an ordinary program");
        }
        Use(null);
    }

    public static void BootTrial(string[] rows)
    {
        KeyRows=rows;
        CadenceRun=SkipCatalog=true;
        Install();
        if (Deferred) { if (BootCompiles!=0 || BootPrograms!=0) throw new Exception("private first UI work"); return; }
        if (BootOnly && (BootCompiles!=753 || BootPrograms!=753 || HookFrames!=0 ||
            (int)materialCache!.GetField("failed",Any)!.GetValue(null)! != 0))
            throw new Exception($"incomplete pre-Main catalog: {BootCompiles}/{BootPrograms} errors={materialCache!.GetField("failed",Any)!.GetValue(null)}");
        if (!BootOnly) Console.WriteLine(FormattableString.Invariant($"BOOT ms={bootMs:F3} HxSL={BootCompiles} GL={BootPrograms} beforeMain=true draws={HookFrames} HxSLBackend=fixture GLBackend=fixture"));
    }

    internal static void Use(ShaderCase? row)
    {
        activePass = row == null ? pass : passes[row.Pass];
        basis.constBits = row?.Bits ?? (BootOnly ? 7 : 0);
        basis.instance = (ShaderInstance)maps.GetOrCreateValue(basis.shader.instanceCache)[basis.constBits];
    }

    internal static Action ChangeOutput()
    {
        var saved = activePass;
        activePass = Blank<Shader>(); activePass.instance = NewInstance();
        return () => activePass = saved;
    }

    internal static Action ChangeBase()
    {
        var saved = basis.instance;
        basis.instance = NewInstance();
        return () => basis.instance = saved;
    }

    internal static void ChangeCache(bool supported)
    {
        cacheClass.INST = supported ? Stock : Blank<Cache>();
        if (BootOnly) return;
        if (supported) FinishPreload(); else PrepareCache();
    }

    internal static void CheckLoadingRender(Action<bool> setClient)
    {
        var render=Sync.GetMethod("LoadingRender",Any)!.CreateDelegate<dc.Hook_Boot.hook_forceRender>();
        var owner=materialCache!.GetField("owner",Any)!;
        var engine=engineClass.CURRENT;
        var mask=MainInstance.mask;
        ChangeCache(false);
        cacheClass.INST=Stock;
        int originalCalls=0, builds=Compiles;
        void Present(dc.Boot _) { originalCalls++; engine.lastTime+=.041; }
        try
        {
            engine.ready=true;
            setClient(false); render(Present,BootInstance); setClient(true);
            engine.ready=false; render(Present,BootInstance); engine.ready=true;
            render(_=>originalCalls++,BootInstance);
            mask.alpha=.5;
            render(b=>{ Present(b); mask.alpha=1; },BootInstance);
            render(b=>{ Present(b); mask.alpha=.5; },BootInstance);
            if(owner.GetValue(null)!=null || Compiles!=builds) throw new Exception("prepared on an unpresented loading mask");
            mask.alpha=1;
            render(Present,BootInstance);
            if(originalCalls!=6 || owner.GetValue(null)==null || Compiles-builds>1)
                throw new Exception("opaque client presentation did not enter one loading slice");
            Console.WriteLine("LOAD-HOOK PASS original=6 denied=5 accepted=1 requiresClient=true requiresReady=true requiresAdvance=true opaqueBeforeAndAfter=true");
            long admitted=(long)materialCache.GetField("admittedFrames",Any)!.GetValue(null)!;
            int walks=SceneWalks;
            var root=MainInstance.root;
            var loading=MainInstance.loading;
            root.alpha=.5; render(Present,BootInstance); root.alpha=1;
            scene.visible=false; render(Present,BootInstance); scene.visible=true;
            loading.bgMask.alpha=double.NaN; render(Present,BootInstance); loading.bgMask.alpha=1;
            root.parent=null!; render(Present,BootInstance); root.parent=scene;
            mask.parent=scene; render(Present,BootInstance); mask.parent=root;
            loading.bgMask.parent=mask; render(Present,BootInstance); loading.bgMask.parent=loading;
            if(originalCalls!=12 || walks!=SceneWalks || admitted!=(long)materialCache.GetField("admittedFrames",Any)!.GetValue(null)!)
                throw new Exception("attached opaque hierarchy was not required");
            Console.WriteLine("COVER PASS fadedRoot hiddenScene nanBackground detachedRoot reparentedMask reparentedBackground original=6 admissions=0 coverWalks=0");
        }
        finally { mask.alpha=1; setClient(true); }
    }

    private static void Seed(Shader s)
    {
        var shared = s.shader = Blank<SharedShader>();
        shared.instanceCache = Blank<IntMap>();
        s.instance = NewInstance();
        maps.GetOrCreateValue(shared.instanceCache)[0] = s.instance;
        stockEffects[s.GetType()] = s;
        if(sourceTypes.ContainsValue(s.GetType()))
        {
            var cls=s.GetType().GetProperty("Class",System.Reflection.BindingFlags.DeclaredOnly|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            cls.GetType().GetProperty("_SHADER")!.SetValue(cls,shared);
        }
    }

    internal static ShaderList? List(params Type[] types)
    {
        ShaderList? head = null;
        for (int i = types.Length-1; i >= 0; --i)
        {
            var s = (Shader)RuntimeHelpers.GetUninitializedObject(types[i]);
            if (stockEffects.TryGetValue(types[i], out var proto))
            { s.instance = proto.instance; s.shader = proto.shader; s.priority = proto.priority; }
            else
            {
                Seed(s);
                if (BootOnly) s.priority = s.GetType().Name switch {
                    "ColorMap"=>40, "ColorSwapping"=>28, "Consume"=>30, "Glitch" or "Intengible"=>90,
                    "GlowKey"=>29, "GradientMap"=>3, "LScatContrib"=>1, "Reflected"=>2, _=>0
                };
            }
            head = new ShaderList(s, head);
        }
        return head;
    }

    private static ShaderList Chain(ShaderList? tail) => new(activePass, new ShaderList(basis, tail));
    public static bool GetCacheClass(ref dc.hxsl._Cache __result) { __result = cacheClass; return false; }
    public static bool ShaderName(HaxeProxy.Runtime.HaxeProxyBase __instance,ref string __result)
    {
        if (__instance is not dc.String s || !names.TryGetValue(s,out var name)) return true;
        __result=name.Value;
        return false;
    }
    public static bool GetEngineClass(ref dc.h3d._Engine_ __result) { __result = engineClass; return false; }
    public static bool ReadOutput(ArrayObj __instance,int __0,ref object __result)
    {
        if (!ReferenceEquals(__instance,outputs)) return true;
        __result = passEntries[__0]; return false;
    }
    public static bool ResolveShader(dc.String __0,ref Shader __result)
    {
        var type = typeof(Shader).Assembly.GetType("dc." + names.GetValue(__0, _ => throw new Exception("missing shader name")).Value, true)!;
        if (!stockEffects.TryGetValue(type,out var proto)) { __result=null!; return false; }
        // CacheFile.resolveShader returns an empty proxy. It is not the renderer's live shader.
        __result = (Shader)RuntimeHelpers.GetUninitializedObject(type);
        __result.shader=proto.shader;
        __result.instance=(ShaderInstance)maps.GetOrCreateValue(proto.shader.instanceCache)[0];
        return false;
    }
    public static bool Lookup(IntMap __instance,int __0,ref object? __result)
    {
        maps.GetOrCreateValue(__instance).TryGetValue(__0,out __result); return false;
    }
    public static IEnumerable<HarmonyLib.CodeInstruction> MapKeysCall(IEnumerable<HarmonyLib.CodeInstruction> instructions)
    {
        int replacements=0, iteratorReads=0;
        var native=typeof(IntMap).GetMethod("keys");
        var iterator=typeof(Hashlink.Virtuals.virtual_hasNext_next_<HaxeProxy.Runtime.HlFunc<int>>);
        foreach (var instruction in instructions)
        {
            if (Equals(instruction.operand,native))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=typeof(MobDrawNative).GetMethod(nameof(Keys));
                replacements++;
            }
            else if (instruction.operand is MethodInfo accessor && accessor.DeclaringType==iterator &&
                accessor.Name is "get_hasNext" or "get_next")
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=typeof(MobDrawNative).GetMethod(accessor.Name=="get_hasNext" ? nameof(ReadHasNext) : nameof(ReadNext));
                iteratorReads++;
            }
            yield return instruction;
        }
        if (replacements!=1 || (TypedAdapter && iteratorReads!=2))
            throw new InvalidOperationException($"unexpected native map iterator calls: keys={replacements} reads={iteratorReads}");
    }

    public static HaxeProxy.Runtime.HlFunc<bool> ReadHasNext(Hashlink.Virtuals.virtual_hasNext_next_<HaxeProxy.Runtime.HlFunc<int>> iterator)
        => Fields<HaxeProxy.Runtime.HlFunc<bool>>.Get(iterator,"hasNext");
    public static HaxeProxy.Runtime.HlFunc<int> ReadNext(Hashlink.Virtuals.virtual_hasNext_next_<HaxeProxy.Runtime.HlFunc<int>> iterator)
        => Fields<HaxeProxy.Runtime.HlFunc<int>>.Get(iterator,"next");

    internal static bool DelayProgramLookup;
    internal static int DelayedLookups, LookupsAtFirstCompile;
    public static Hashlink.Virtuals.virtual_hasNext_next_<HaxeProxy.Runtime.HlFunc<int>> Keys(IntMap map)
    {
        if (DelayProgramLookup && DelayedLookups < 10)
        {
            DelayedLookups++;
            System.Threading.Thread.Sleep(10);
        }
        var keys = maps.GetOrCreateValue(map).Keys.ToArray();
        int i=0;
        var iterator=Blank<Hashlink.Virtuals.virtual_hasNext_next_<HaxeProxy.Runtime.HlFunc<int>>>();
        // Fill the modeled HL fields directly. A tiered fixture caller can inline the
        // real proxy setter, which requires an initialized native VM.
        Fields<HaxeProxy.Runtime.HlFunc<bool>>.Store(iterator,()=>i<keys.Length,"hasNext");
        Fields<HaxeProxy.Runtime.HlFunc<int>>.Store(iterator,()=>keys[i++],"next");
        return iterator;
    }
    public static bool Subscribe(Hook_Cache.hook_link __0) { select = __0; return false; }
    private static int nextProgramId;
    public static bool NewRuntime(RuntimeShader __instance) { __instance.id=++nextProgramId; return false; }
    private static readonly Dictionary<(Cache,ShaderList),int> signatureIds=new();
    private static readonly Dictionary<RuntimeShaderData,StageSpec[]> vertexInputs=new();
    private static readonly Dictionary<int,RuntimeShaderData> linkedVertex=new();
    private static int nextHandle=1000000;
    internal static Action? OnCoveredPresent;
    internal static Action? OnDriverSelect, OnGlBuild;
    internal static bool RenderLoadingFrame = true, SwapLoadingFrame = true, FrontCovered;
    internal static int LoadingSwaps;
    private static double displayClock;
    public static bool GetWindowClass(ref dc.hxd._Window __result) { __result=windowClass; return false; }
    internal static dc.h3d.impl.Hook_GlDriver.hook_selectShader? driverObserver;
    public static bool ObserveDriver(dc.h3d.impl.Hook_GlDriver.hook_selectShader __0) { driverObserver=__0; return false; }
    public static bool PresentLoading()
    {
        CoveredPresents++;
        if (PresentationOverride != null) { ForceRender(PresentationOverride); return false; }
        ForceRender(()=>{
            OnCoveredPresent?.Invoke();
            var engine = engineClass.CURRENT;
            if (RenderLoadingFrame) engine.lastTime = ++displayClock;
            if (!engine.ready || !SwapLoadingFrame) return;
            windowClass.inst.window.lastFrame = ++displayClock;
            FrontCovered = RenderLoadingFrame && MainInstance.isLoading && MainInstance.mask.alpha == 1;
            LoadingSwaps++;
        });
        return false;
    }
    internal static Action? PresentationOverride;
    // The game's own frame, not a forced one: hxd.System runs Engine.render, whose Boot.render
    // executes inside the installed render-event adapter (PlayerTint.BeforeRender/AfterRender).
    // Engine.render advances lastTime after the scene; the loop presents only a ready engine.
    private static readonly Action renderEnter = typeof(PlayerTint).GetMethod("BeforeRender",Any)!.CreateDelegate<Action>();
    private static readonly Action renderLeave = typeof(PlayerTint).GetMethod("AfterRender",Any)!.CreateDelegate<Action>();
    internal static Action? NativeScene;
    internal static int NativeFrames, NativeSwaps;
    internal static void NativeLoadingFrame()
    {
        NativeFrames++;
        var engine = engineClass.CURRENT;
        bool opaque = MainInstance.isLoading && MainInstance.mask.visible && MainInstance.mask.alpha >= 1;
        if (RenderLoadingFrame)
        {
            renderEnter();
            try { NativeScene?.Invoke(); }
            finally { renderLeave(); }
            engine.lastTime = ++displayClock;
        }
        if (!engine.ready || !SwapLoadingFrame) return;
        windowClass.inst.window.lastFrame = ++displayClock;
        FrontCovered = RenderLoadingFrame && opaque;
        NativeSwaps++;
    }
    internal static (double Px,int Handle) DrawProgram(RuntimeShader runtime, dc.h2d.Drawable body)
    {
        if (driverObserver != null && !ObserveAllSelections) driverObserver((d,r)=>d.selectShader(r),CurrentDriver,runtime);
        else CurrentDriver.selectShader(runtime);
        int h=CurrentDriver.curShader.p ?? 0;
        bool moved=linkedVertex.TryGetValue(h,out var vertex) && vertexInputs[vertex].Any(s=>s.Type==typeof(DynamicShader));
        return (moved ? Submit(body).x-body.absX : 0,h);
    }
    public static bool DriverSelect(dc.h3d.impl.Driver __instance,RuntimeShader __0,ref bool __result)
    {
        __result = ObserveAllSelections && driverObserver != null ?
            driverObserver(SelectProgram, (dc.h3d.impl.GlDriver)__instance, __0) :
            SelectProgram((dc.h3d.impl.GlDriver)__instance, __0);
        return false;
    }
    internal static bool ObserveAllSelections;
    private static bool SelectProgram(dc.h3d.impl.GlDriver target,RuntimeShader __0)
    {
        OnDriverSelect?.Invoke();
        var table=maps.GetOrCreateValue(target.programs);
        if (__0.id==PriorId) { Restores++; target.curShader=(dc.h3d.impl._GlDriver.CompiledProgram)table[PriorId]; return true; }
        if (FailGpu && (!TypedAdapter || !table.ContainsKey(__0.id))) throw new InvalidOperationException("fixture GPU link failure");
        if (!TypedAdapter)
        {
            target.curShader=Blank<dc.h3d.impl._GlDriver.CompiledProgram>();
            GpuPrepares++; return true;
        }
        if (!table.TryGetValue(__0.id,out var entry))
        {
            OnGlBuild?.Invoke();
            var compiled=Blank<dc.h3d.impl._GlDriver.CompiledProgram>();
            compiled.p=++nextHandle;
            if (__0.vertex is { } vertex) linkedVertex.Add(compiled.p.Value,vertex);
            table[__0.id]=entry=compiled;
            GpuPrepares++;
        }
        target.curShader=(dc.h3d.impl._GlDriver.CompiledProgram)entry;
        return true;
    }
    public static bool Register(CacheFile __instance,RuntimeShader __0,ShaderList __1)
    {
        var root = __instance.linkCache;
        for(var n = __1; n != null; n = n.next)
        {
            root.next ??= Blank<IntMap>();
            var children = maps.GetOrCreateValue(root.next);
            if (!children.TryGetValue(n.s.instance.id,out var child))
                children[n.s.instance.id] = child = Blank<SearchMap>();
            root = (SearchMap)child;
        }
        root.linked = __0;
        return false;
    }

    public static bool Link(Cache __instance,ShaderList __0,ref RuntimeShader __result)
    {
        __result = ShaderAbi.Entry != null ? ShaderAbi.Invoke(__instance,__0) :
            select != null ? select(LinkOriginal,__instance,__0) : LinkOriginal(__instance,__0);
        return false;
    }
    private sealed record StageSpec(Type Type,int Bits,int Priority);
    private static readonly Dictionary<RuntimeShader,StageSpec[]> inputs=new();
    public static bool PrivateCompile(Cache __instance,ShaderList __0,ref RuntimeShader __result)
    {
        __result = CompileObserver != null ? CompileObserver(CompileProgram, __instance, __0) : CompileProgram(__instance, __0);
        return false;
    }
    internal static Hook_Cache.hook_compileRuntimeShader? CompileObserver;
    private static RuntimeShader CompileProgram(Cache __instance,ShaderList __0)
    {
        if (__instance is CacheFile) throw new InvalidOperationException("private compiler reached the reporter");
        Compiles++;
        OnPrivateCompile?.Invoke();
        var __result=Blank<RuntimeShader>();
        if (!signatureIds.TryGetValue((__instance,__0),out int id)) signatureIds.Add((__instance,__0),id=++nextProgramId);
        __result.id=id;
        __result.vertex=Blank<RuntimeShaderData>();
        var specs=new List<StageSpec>();
        for(var n=__0;n!=null;n=n.next)
            specs.Add(new(n.s.shader != null && privateSources.TryGetValue(n.s.shader,out var t) ? t : n.s.GetType(),n.s.constBits,n.s.priority));
        inputs.Add(__result,specs.ToArray());
        vertexInputs.Add(__result.vertex,inputs[__result]);
        return __result;
    }
    private static RuntimeShader LinkOriginal(Cache cache,ShaderList shaders)
    {
        if (cache is not CacheFile)
        {
            if (BootOnly)
            {
                for (var n=shaders; n!=null; n=n.next)
                    if (n.s is DynamicShader) { ColdRequests++; throw new Exception("carrier reached a replacement stock cache"); }
            }
            else Compiles++;
            return Blank<RuntimeShader>();
        }
        NativeLinks++;
        var root = cache.linkCache;
        bool augmented = false;
        for (var n = shaders; n != null; n = n.next)
        {
            augmented |= n.s is DynamicShader;
            root = root?.next?.get(n.s.instance.id) as SearchMap;
        }
        if (root?.linked is {} linked) return linked;
        if (augmented && !ModelFallback) { ColdRequests++; throw new InvalidOperationException("uncached augmented submission"); }
        var fallback=Blank<RuntimeShader>();
        if (ModelFallback) Register(Stock,fallback,shaders);
        return fallback;
    }
    internal static RuntimeShader CompileBody(dc.h2d.Drawable body)
    {
        var chain = Chain(body.shaders);
        var result=Stock.link(chain);
        if (!ReferenceEquals(chain.next.next,body.shaders)) throw new Exception("sprite and renderer tails disagree");
        return result;
    }

    // Parameter order decoded from the pinned HxSL sources. A unique (sprite stage, slot)
    // stands for each live uniform value, including two different textures named "texture".
    private static readonly Dictionary<Type,string[]> uniformsByStage=new()
    {
        [typeof(dc.shader.Base2d)]="zValue texture isRelative color absoluteMatrixA absoluteMatrixB filterMatrixA filterMatrixB hasUVPos uvPos killAlpha pixelAlign halfPixelInverse viewport displaceOcc flipY depthValue".Split(' '),
        [typeof(dc.shader.Outline)]="texture color threshold uvScale sprScaleX sprScaleY".Split(' '),
        [typeof(dc.shader.NormalMap)]=new[]{"texture","scale"},
        [typeof(dc.shader.DefLighted)]=new[]{"depth"},
        [typeof(dc.shader.GlowKey)]="animated colorsCount colorKeys innerColors outerColors power animationMap animationParams glowColorFactor".Split(' '),
        [typeof(dc.shader.ColorMap)]=new[]{"map"},
        [typeof(dc.h3d.shader.ColorMatrix)]=new[]{"matrix"},
        [typeof(DynamicShader)]=new[]{"mobDrawOffset"}
    };
    internal static void CompareMaterial(ShaderCase row,dc.h2d.Drawable body,RuntimeShader result)
    {
        if (!TypedAdapter) return;
        var stock=Chain(row.Tail);
        var native=LinkOriginal(Stock,stock);
        if (!row.Eligible)
        {
            if (!ReferenceEquals(result,native)) throw new Exception("native fallback changed the material "+row);
            return;
        }
        static List<Shader> Stages(ShaderList chain)
        {
            var stages=new List<Shader>();
            for(var n=chain;n!=null;n=n.next) stages.Add(n.s);
            return stages;
        }
        var stockStages=Stages(stock).Where(s => s is not DynamicShader).ToList();
        var live=Stages(Chain(body.shaders));
        var compiled=vertexInputs[result.vertex];
        var bindings=new List<(string,Shader,int)>();
        var expected=new List<(string,Shader,int)>();
        void Bind(List<(string,Shader,int)> list,Type type,Shader supplier)
        {
            if (uniformsByStage.TryGetValue(type,out var names))
                for(int slot=0;slot<names.Length;slot++) list.Add((names[slot],supplier,slot));
        }
        foreach(var s in stockStages) Bind(expected,s.GetType(),s);
        if(compiled.Length!=live.Count) throw new Exception("stage count "+row);
        int j=0;
        for(int i=0;i<compiled.Length;i++)
        {
            var actual=live[i];
            var spec=compiled[i];
            if(spec.Type!=actual.GetType() || spec.Priority!=actual.priority || spec.Bits!=actual.constBits)
                throw new Exception($"compiled {spec} differs from native {actual.GetType().Name}/{actual.constBits}/{actual.priority} in {row}");
            if(spec.Type==typeof(DynamicShader)) continue;
            if(!ReferenceEquals(actual,stockStages[j++])) throw new Exception("incorrect uniform supplier "+row);
            Bind(bindings,spec.Type,actual);
        }
        if (j!=stockStages.Count || !bindings.SequenceEqual(expected)) throw new Exception("uniform slot/value mismatch "+row);
    }

    internal static ShaderList MakeDrawChain() => Chain(null);
    internal static void RenderCached(ShaderList chain,dc.h2d.Drawable body,bool rebind)
    {
        var head=body.shaders;
        if(rebind) { chain.next.next=head; Stock.link(chain); return; }
        var a=head; var b=chain.next.next;
        while(a!=null && b!=null && ReferenceEquals(a.s.instance,b.s.instance)) {a=a.next; b=b.next;}
        chain.next.next=head;
        if(a!=null || b!=null) Stock.link(chain);
    }
}

