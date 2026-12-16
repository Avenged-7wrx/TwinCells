using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.hxsl;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private sealed partial class ClientMobDraw
        {
            private static partial class MaterialCache
            {
                private sealed record Material(ShaderList Chain, ShaderList Evaluated, Key Key, Key Tail);
                private sealed record Ready(int Index, RuntimeShader Runtime, int Id, dc.h3d.impl._GlDriver.CompiledProgram Program,
                    int Handle, Witness? Witness);
                private sealed class Slot(Recipe recipe, Key? priorities = null)
                {
                    internal readonly Recipe Recipe = recipe;
                    internal readonly Key? Priorities = priorities;
                    internal Material? Material;
                    internal Ready? Ready;
                    internal RuntimeShader? Pending;
                    internal bool Resolved;
                    internal long ActiveTicks;
                }
                private sealed class Witness(string label)
                {
                    internal readonly string Label = label;
                    internal long Links, Moving;
                    internal double X, Y;
                }

                private static readonly Dictionary<Key, Ready> prepared = new();
                private static readonly HashSet<Key> tails = new();
                private static Recipe[] catalog = Array.Empty<Recipe>();
                private static readonly List<Slot> slots = new();
                private static readonly HashSet<Key> knownShapes = new();
                private static readonly Key[] requested = new Key[64];
                private static int requestCount;
                private static readonly bool measureMaterials = Environment.GetEnvironmentVariable("TC_SHADER_TIMING") == "1";
                private static CacheFile? owner;
                private static dc.h3d.impl.GlDriver? ownerDriver;
                private static Cache? compiler;
                private static Shader? carrier;
                private static int basePriority, cursor, generation, preparedCount, ordinaryCount, setupRuns, failed;
                private static long setupTicks, repairSlices, repairOverruns, maximumRepairTicks, hits;
                private static Witness? primary, alternate;
                private static bool reporting;
                internal static bool Guarding => adapter is { IsApplied: true };
                private static long Stage(int id, int priority) => ((long)id << 32) | (uint)priority;
                internal static bool Allows(ShaderList? list)
                {
                    if (!Guarding || tails.Count == 0 || !ReadKey(list?.HashlinkPointer ?? 0, out var key)) return false;
                    if (tails.Contains(key)) return true;
                    // Store values only. Preparing clones, growing the catalog and touching
                    // the native compiler are restricted to the next opaque load.
                    if (requestCount < requested.Length && knownShapes.Contains(key.Instances))
                    {
                        for (int i = 0; i < requestCount; i++) if (requested[i] == key) return false;
                        requested[requestCount++] = key;
                    }
                    return false;
                }

                private static void LearnPriorities()
                {
                    for (int i = 0; i < requestCount; i++)
                    {
                        var tail = requested[i];
                        var priorities = tail.Priorities;
                        for (int j = 0; j < catalog.Length; j++)
                        {
                            var slot = slots[j];
                            if (slot.Material?.Tail.Instances != tail.Instances) continue;
                            if (!slots.Exists(s => ReferenceEquals(s.Recipe, slot.Recipe) && s.Priorities == priorities))
                                slots.Add(new Slot(slot.Recipe, priorities));
                        }
                    }
                    requestCount = 0;
                }

                private static RuntimeShader? Resident(Cache cache, ShaderList chain)
                {
                    var node = cache.linkCache;
                    for (var n = chain; n != null; n = n.next)
                    {
                        node = node?.next?.get(n.s.instance.id) as SearchMap;
                        if (node == null) return null;
                    }
                    return node.linked;
                }

                private static void Bind(CacheFile cache, dc.h3d.impl.GlDriver driver, int priority)
                {
                    // A driver replacement leaves the stock trie and shader instances intact.
                    // A different CacheFile must resolve each disk specialization again.
                    bool newCache = !ReferenceEquals(owner, cache) || basePriority != priority;
                    prepared.Clear();
                    tails.Clear();
                    knownShapes.Clear();
                    Volatile.Write(ref primary, null);
                    Volatile.Write(ref alternate, null);
                    preparedCount = ordinaryCount = cursor = 0;
                    generation++;
                    foreach (var slot in slots)
                    {
                        slot.Pending = newCache ? null : slot.Pending ?? slot.Ready?.Runtime;
                        slot.Ready = null;
                        slot.ActiveTicks = 0;
                        if (newCache) { slot.Material = null; slot.Resolved = false; }
                    }
                    if (newCache)
                    {
                        variants.Clear();
                        sources.Clear();
                        outputs.Clear();
                        var linkers = cache.linkers;
                        for (int i = 0; i < linkers.length; i++)
                            if (linkers.getDyn(i) is Hashlink.Virtuals.virtual_shader_vars_ entry &&
                                entry.shader.shader?.data?.name?.ToString() is { } name && name.StartsWith("shaderLinker_", StringComparison.Ordinal))
                                outputs[name.Substring(13)] = entry.shader;
                        compiler = new Cache { constsToGlobal = cache.constsToGlobal };
                    }
                    owner = cache;
                    ownerDriver = driver;
                    basePriority = priority;
                    if (carrier == null)
                    {
                        program ??= new SharedShader(VertexProgram.AsHaxeString());
                        carrier = new DynamicShader(program);
                        carrier.updateConstantsFinal(null);
                    }
                }

                // Select and put the renderer's original program back once per batch.
                private static RuntimeShader? CurrentProgram(dc.h3d.impl.GlDriver driver)
                {
                    var active = driver.curShader;
                    if (active == null) return null;
                    var ids = driver.programs.keys();
                    while (ids.hasNext.Invoke())
                    {
                        int id = ids.next.Invoke();
                        if (ReferenceEquals(driver.programs.get(id), active)) return new RuntimeShader { id = id };
                    }
                    return null;
                }

                private static bool IsResident(Ready ready)
                {
                    // IntMap.get is declared dynamic in GameProxy. Keep identity comparison
                    // statically bound on the draw thread.
                    object? current = ownerDriver!.programs.get(ready.Id);
                    return ReferenceEquals(current, ready.Program) && ready.Program.p == ready.Handle;
                }

                private static bool NeedsPreparation(Slot slot) =>
                    !slot.Resolved || slot.Material != null && (slot.Ready == null || !IsResident(slot.Ready));

                // The pinned RuntimeShader constructor reserves an ID from the same global
                // UID as stock. Never overwrite/remove a program, or mutate a registered runtime.
                private static RuntimeShader FreeProgram(RuntimeShader runtime)
                {
                    if ((object?)ownerDriver!.programs.get(runtime.id) == null) return runtime;
                    var copy = new RuntimeShader {
                        vertex = runtime.vertex, fragment = runtime.fragment, globals = runtime.globals,
                        signature = runtime.signature, spec = runtime.spec
                    };
                    while ((object?)ownerDriver.programs.get(copy.id) != null) copy.id = new RuntimeShader().id;
                    return copy;
                }

                private static bool Prepare(int index, long sliceEnd, long loadEnd)
                {
                    var slot = slots[index];
                    if (!slot.Resolved)
                    {
                        slot.Material = BuildMaterial(slot.Recipe, slot.Priorities);
                        slot.Resolved = true;
                    }
                    if (slot.Material is not { } m) return true;
                    var old = slot.Ready;
                    if (old != null && IsResident(old)) return true;
                    if (Stopwatch.GetTimestamp() >= loadEnd) return false;
                    if (slot.Pending == null)
                    {
                        long start = Stopwatch.GetTimestamp();
                        slot.Pending = old?.Runtime ?? compiler!.compileRuntimeShader(m.Evaluated);
                        if (old == null) Timing(index, "hxsl", start);
                        if (Stopwatch.GetTimestamp() >= sliceEnd) return false;
                    }
                    long glStart = Stopwatch.GetTimestamp();
                    var runtime = FreeProgram(slot.Pending);
                    ownerDriver!.selectShader(runtime);
                    if (ownerDriver.programs.get(runtime.id) is not dc.h3d.impl._GlDriver.CompiledProgram p ||
                        p.p is not > 0 || !ReferenceEquals(ownerDriver.curShader, p))
                        throw new InvalidOperationException("Corrected shader was not built and selected in its free slot");
                    Timing(index, "gl", glStart);
                    owner!.addToCache(runtime, m.Chain);
                    if (!ReferenceEquals(Resident(owner, m.Chain), runtime))
                        throw new InvalidOperationException("Private shader registration failed");
                    var witness = old?.Witness;
                    var recipe = slot.Recipe;
                    if (recipe.Guardian && slot.Priorities == null && witness == null)
                    {
                        witness = new Witness($"{recipe.Pass}/7:NormalMap[0]+DirLighted[0]+GlowKey[0] ids={m.Key}");
                        if (recipe.Pass == "ad70e08c") Volatile.Write(ref primary, witness);
                        else Volatile.Write(ref alternate, witness);
                    }
                    prepared[m.Key] = slot.Ready = new Ready(index, runtime, runtime.id, p, p.p.Value, witness);
                    tails.Add(m.Tail);
                    knownShapes.Add(m.Tail.Instances);
                    slot.Pending = null;
                    if (old == null && slot.Priorities == null)
                    {
                        preparedCount++;
                        if (recipe.Ordinary) ordinaryCount++;
                    }
                    return true;
                }

                private static void Timing(int index, string step, long start)
                {
                    if (measureMaterials)
                        Serilog.Log.Information("[TwinCells] MobShaderTiming generation={Generation} material={Index} pass={Pass:l} step={Step:l} ms={Ms:F4}",
                            generation, index, slots[index].Recipe.Pass, step, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }

                // Yield between indivisible compiler/driver calls. Restore the actual prior
                // program before every loading-screen present, including failed builds.
                private static void Slice(dc.h3d.impl.GlDriver driver, ref int index, int end, long loadEnd)
                {
                    var active = driver.curShader;
                    RuntimeShader? prior = null;
                    bool saved = false;
                    long start = Stopwatch.GetTimestamp();
                    long sliceEnd = Math.Min(loadEnd, start + Stopwatch.Frequency / 250);
                    int first = index;
                    try
                    {
                        // Resolving a material or looking up the active GL program can itself
                        // take a slice. Let the first pending stage advance before yielding.
                        while (index < end && (index == first || Stopwatch.GetTimestamp() < sliceEnd))
                        {
                            if (Stopwatch.GetTimestamp() >= loadEnd) break;
                            var slot = slots[index];
                            if (NeedsPreparation(slot))
                            {
                                if (!saved)
                                {
                                    prior = CurrentProgram(driver);
                                    if (active != null && prior == null) throw new InvalidOperationException("Unknown active shader");
                                    saved = true;
                                }
                                long began = measureMaterials ? Stopwatch.GetTimestamp() : 0;
                                bool complete = false;
                                try { if (!(complete = Prepare(index, sliceEnd, loadEnd))) break; }
                                catch { failed++; } // Revisit this slot on the next transition.
                                finally
                                {
                                    if (measureMaterials)
                                    {
                                        slot.ActiveTicks += Stopwatch.GetTimestamp() - began;
                                        if (complete && slot.Ready != null)
                                        {
                                            Serilog.Log.Information("[TwinCells] MobShaderTiming generation={Generation} material={Index} pass={Pass:l} step=total ms={Ms:F4}",
                                                generation, index, slot.Recipe.Pass, slot.ActiveTicks * 1000d / Stopwatch.Frequency);
                                            slot.ActiveTicks = 0;
                                        }
                                    }
                                }
                            }
                            index++;
                        }
                    }
                    finally
                    {
                        if (prior != null && !ReferenceEquals(driver.curShader, active)) driver.selectShader(prior);
                        else if (active == null && saved) driver.curShader = null!;
                        repairSlices++;
                        long elapsed = Stopwatch.GetTimestamp() - start;
                        maximumRepairTicks = Math.Max(maximumRepairTicks, elapsed);
                        if (elapsed > Stopwatch.Frequency / 120) repairOverruns++;
                    }
                }

                private static bool maintaining, checkedLink;
                internal static bool PresentingCover { get; private set; }
                internal static void AtLoadBoundary(dc.Main main, dc.Boot boot)
                {
                    if (maintaining) return;
                    maintaining = true;
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        if (Cache.Class.INST is not CacheFile cache ||
                            dc.h3d.Engine.Class.CURRENT is not { ready: true, driver: dc.h3d.impl.GlDriver driver } engine ||
                            dc.hxd.Window.Class.inst?.window is not { } window ||
                            boot.s2d?.ctx?.baseShader is not dc.shader.Base2d basis) return;
                        // On the pinned engine lastTime advances after Scene.render/end. SDL
                        // writes lastFrame with the same clock after its native window swap.
                        // forceRender can return after skipping either of those operations.
                        bool Present()
                        {
                            double rendered = engine.lastTime, swapped = window.lastFrame;
                            PresentingCover = true;
                            try { boot.forceRender(); }
                            finally { PresentingCover = false; }
                            return engine.lastTime > rendered && window.lastFrame > swapped &&
                                window.lastFrame >= engine.lastTime && engine.ready && Covered(main, boot) &&
                                ReferenceEquals(dc.Boot.Class.ME, boot) && ReferenceEquals(Cache.Class.INST, cache) &&
                                ReferenceEquals(dc.h3d.Engine.Class.CURRENT, engine) && ReferenceEquals(engine.driver, driver) &&
                                ReferenceEquals(dc.hxd.Window.Class.inst?.window, window) &&
                                ReferenceEquals(boot.s2d?.ctx?.baseShader, basis);
                        }

                        bool changed = !ReferenceEquals(cache, owner) || !ReferenceEquals(driver, ownerDriver) || basePriority != basis.priority;
                        // Checking the resident map does not select a driver program. A fully
                        // warm visit needs neither a forced scene draw nor an SDL swap.
                        if (!changed && checkedLink && Guarding && requestCount == 0 && !slots.Exists(NeedsPreparation)) return;
                        // The forced scene draws the stock loading mask too. Unless the game's own last
                        // frame already put the opaque cover on screen, keep stock rendering until a later
                        // load presents it.
                        if (!CoverPresented(engine, window)) return;
                        if (!Present()) return;
                        if (catalog.Length == 0)
                        {
                            catalog = ReadCatalog();
                            foreach (var recipe in catalog) slots.Add(new Slot(recipe));
                        }
                        LearnPriorities();
                        if (changed) Bind(cache, driver, basis.priority);
                        Resume();
                        // The two guardian passes and the ordinary crowd control finish
                        // before returning to the native factory/reveal continuation.
                        const int essential = 3;
                        int critical = 0;
                        while (critical < essential)
                        {
                            Slice(driver, ref critical, essential, long.MaxValue);
                            if (critical < essential && !Present()) return;
                        }
                        if (cursor < essential) cursor = essential;
                        long limit = start + Stopwatch.Frequency / 2;
                        while (cursor < slots.Count && Stopwatch.GetTimestamp() < limit)
                        {
                            Slice(driver, ref cursor, slots.Count, limit);
                            if (cursor < slots.Count && !Present()) return;
                        }
                        if (cursor >= slots.Count) cursor = essential;
                        if (!checkedLink && slots[0].Ready is { } ready)
                        {
                            Action<Ready, Witness, nint> record = RecordLink;
                            RuntimeHelpers.PrepareMethod(record.Method.MethodHandle);
                            CheckBootLink(slots[0].Material!, ready);
                            checkedLink = true;
                        }
                    }
                    finally
                    {
                        maintaining = false;
                        if (setupRuns == 0) setupTicks = Stopwatch.GetTimestamp() - start;
                        setupRuns++;
                    }
                }

                internal static void Resume()
                {
                    if (carrier != null && adapter is { IsApplied: false }) adapter.Apply();
                }

                internal static void Leave(bool retired=false)
                {
                    if (!retired && (rendering || applied != null || retryHead != null)) return;
                    if (adapter is { IsApplied: true }) adapter.Undo();
                    Arm(0);
                    reporting = false;
                    if (!retired) return;
                    prepared.Clear();
                    slots.Clear();
                    catalog = Array.Empty<Recipe>();
                    sources.Clear();
                    variants.Clear();
                    outputs.Clear();
                    tails.Clear();
                    knownShapes.Clear();
                    owner=null; ownerDriver=null; compiler=null; carrier=null; program=null; zeroOffset=null;
                    primary=alternate=null;
                    requestCount=cursor=preparedCount=ordinaryCount=0;
                    checkedLink=false;
                }

                internal static void Report(string phase)
                {
                    Volatile.Write(ref reporting, true);
                    Serilog.Log.Information("[TwinCells] MobShaderCache linked={Linked} ordinaryLinked={Ordinary} generation={Generation} prepareErrors={Errors} setupRuns={Setup} firstCoveredMs={Boot:F3} repairs={Repairs} repairOverruns={Over} maxRepairMs={Max:F3} phase={Phase:l}",
                        Volatile.Read(ref preparedCount), Volatile.Read(ref ordinaryCount), Volatile.Read(ref generation),
                        Volatile.Read(ref failed), Volatile.Read(ref setupRuns), Volatile.Read(ref setupTicks)*1000d/Stopwatch.Frequency,
                        Volatile.Read(ref repairSlices), Volatile.Read(ref repairOverruns), Volatile.Read(ref maximumRepairTicks)*1000d/Stopwatch.Frequency, phase);
                    Report(Volatile.Read(ref primary), phase);
                    Report(Volatile.Read(ref alternate), phase);
                    if (actor != 0 && phase != "stats")
                        Serilog.Log.Information("[TwinCells] MobShaderActor actor={Actor:X} gpuDraws={Draws} program={Program} handle={Handle} offsetX={X} offsetY={Y} phase={Phase:l}",
                            (long)actor, actorDraws, drawnProgram, drawnHandle, drawnX, drawnY, phase);
                }

                private static void Report(Witness? w, string phase)
                {
                    if (w == null) return;
                    Serilog.Log.Information("[TwinCells] MobShaderKey material={Material:l} warmLinks={Links} movingLinks={Moving} offsetX={X} offsetY={Y} phase={Phase:l}",
                        w.Label, Volatile.Read(ref w.Links), Volatile.Read(ref w.Moving), Volatile.Read(ref w.X), Volatile.Read(ref w.Y), phase);
                }
            }
        }

        // Main.transition invokes this factory after its fade to opaque and before its single
        // hideLoading call. The factory can replace CacheFile, so inspect it after it returns.
        private static bool insideLevelFactory;
        private static bool clientTransitionInstalled;
        internal static void ShaderTitleReached() => ClientMobDraw.RetireShaders();
        internal static void ShaderSessionChanged()
        {
            if (!s_hooksInstalled || !clientTransitionInstalled && LobbySession.NetRef is not { IsHost: false }) return;
            MainThreadPump.EnqueueMainThreadCoalesced("mobs:shader-session", ApplyShaderSession);
        }

        private static void ApplyShaderSession()
        {
            bool client = LobbySession.NetRef is { IsHost: false };
            if (client == clientTransitionInstalled) return;
            if (client)
            {
                ClientMobDraw.ResumeShaders();
                dc.Hook_Main.transition += PrepareClientTransition;
            }
            else
            {
                dc.Hook_Main.transition -= PrepareClientTransition;
                ClientMobDraw.LeaveShaders();
            }
            clientTransitionInstalled = client;
        }

        // Continue can capture Main.transition after the pump has spent its 64 actions.
        // Synchronize at the main-thread launch as well as at the queued session change.
        internal static void BeforeClientShaderLaunch()
        {
            if (!s_hooksInstalled || clientTransitionInstalled || !IsClient(LobbySession.NetRef)) return;
            try { ApplyShaderSession(); }
            catch (Exception e) { Serilog.Log.Warning("Mob shader subscription failed {Error}", e.Message); }
        }
        private static void PrepareClientTransition(dc.Hook_Main.orig_transition orig, dc.Main main, int? color,
            HaxeProxy.Runtime.HlFunc<dc.libs.Process> next, HaxeProxy.Runtime.Ref<bool> pause, double? duration,
            Hashlink.Virtuals.virtual_bossRuneActivated_gameTimeS_level_ data)
        {
            if (!IsClient(LobbySession.NetRef) || main.curProcess == null)
            {
                orig(main, color, next, pause, duration, data);
                return;
            }
            if (main.curProcess is dc.pr.TitleScreen) ClientMobDraw.ResumeShaders();
            orig(main, color, () => {
                bool previous = insideLevelFactory;
                insideLevelFactory = true;
                try
                {
                    var process = next();
                    if (process is dc.pr.Game && IsClient(LobbySession.NetRef)) PrepareClientLevel(main);
                    else ClientMobDraw.RetireShaders();
                    return process;
                }
                finally { insideLevelFactory = previous; }
            }, pause, duration, data);
        }

        private static void PrepareClientLevel(dc.Main? main)
        {
            if (main == null || !main.isLoading || !MultiplayerSettingsStorage.EnableMobsSync) return;
            try { ClientMobDraw.RepairShaders(main); }
            catch (Exception e) { Serilog.Log.Warning("Mob shader load failed {Error}", e.Message); }
        }
        internal static void ReportMobShaders() { if (IsClient(LobbySession.NetRef)) ClientMobDraw.ReportShaders("stats"); }
        internal static void ReportMobShaderWindow(string phase) => ClientMobDraw.ReportShaders(phase);
    }
}
