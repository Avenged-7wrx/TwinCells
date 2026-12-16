using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Entity = dc.Entity;
using dc.en;
using dc.hxsl;
using dc.h3d;
using Boot = dc.Hook_Boot;
using Type = System.Type;
using HarmonyLib;
using Sprite = dc.h2d.Object;

// The fixture supplies only VM fields, native calls and the unrelated level/AI configuration.
// All packet admission, movement math, render bracketing, hit matching and snapshot builders run
// in the built TwinCells.dll. A test process has no HashLink heap, socket, or game loop.
public static partial class MobDrawNative
{
    private static readonly Harmony patches = new("TwinCells.Offline.MobDraw");
    internal static readonly Type Sync = typeof(NetNode).Assembly.GetType(
        "DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization", true)!;
    internal const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    internal static bool Boss, FailPlacement, FailSecondAxis, FailRestoreX, FailUnlink, FailEnd;
    internal static bool VerticalSync;
    internal static double InterpolationAlpha = .5;
    internal static int UnlinkFaults;
    internal static Vector? Uniform;
    internal static Boot.hook_render? Render;
    internal static dc.h2d.Drawable? UnlinkFaultOwner;
    private static readonly ConditionalWeakTable<dc.hl.types.ArrayDyn, Vector> uniforms = new();
    private static readonly ConditionalWeakTable<Entity, SlotTransform> slots = new();

    private sealed record SlotTransform(double ScaleX, double ShiftX, double ScaleY, double ShiftY);
    internal static void SetSlots(Entity entity, double scale, double shift, double? scaleY = null, double? shiftY = null) =>
        slots.AddOrUpdate(entity, new(scale, shift, scaleY ?? scale, shiftY ?? shift));

    private static class Fields<T>
    {
        private static readonly ConditionalWeakTable<object, Dictionary<string,T>> values = new();
        public static T Get(object owner, string name) =>
            values.TryGetValue(owner, out var row) && row.TryGetValue(name, out var value) ? value : default!;
        public static void Set(object owner, T value, string name)
        {
            if (FailSecondAxis && (name == "absY" || (name == "y" && ReferenceEquals(owner, Uniform))))
            { FailSecondAxis = false; throw new InvalidOperationException("draw Y"); }
            if (FailRestoreX && (name == "absX" || (name == "x" && ReferenceEquals(owner, Uniform))))
                throw new InvalidOperationException("restore X");
            if (FailUnlink && name == "shaders" && ReferenceEquals(owner, UnlinkFaultOwner))
            {
                UnlinkFaults++;
                throw new InvalidOperationException("shader unlink");
            }
            Store(owner, value, name);
        }
        public static void Store(object owner, T value, string name) => values.GetOrCreateValue(owner)[name] = value;
    }

    public static IEnumerable<CodeInstruction> FieldBody(MethodBase __originalMethod)
    {
        var method = (MethodInfo)__originalMethod;
        bool get = method.Name.StartsWith("get_", StringComparison.Ordinal);
        var value = get ? method.ReturnType : method.GetParameters()[0].ParameterType;
        var storage = typeof(Fields<>).MakeGenericType(value);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        if (!get) yield return new CodeInstruction(OpCodes.Ldarg_1);
        int offset = TypedAdapter ? ShaderAbi.Offset(method.DeclaringType!, method.Name.Substring(4)) : 0;
        if (offset != 0)
        {
            yield return new CodeInstruction(OpCodes.Ldc_I4,offset);
            var kind = value == typeof(int) ? "Int" : value == typeof(double) ? "Double" : value == typeof(bool) ? "Bool" : "Ref";
            var op = typeof(ShaderAbi).GetMethod((get ? "Get" : "Set") + kind)!;
            yield return new CodeInstruction(OpCodes.Call,op.IsGenericMethod ? op.MakeGenericMethod(value) : op);
            yield return new CodeInstruction(OpCodes.Ret);
            yield break;
        }
        yield return new CodeInstruction(OpCodes.Ldstr, method.Name.Substring(4));
        yield return new CodeInstruction(OpCodes.Call, storage.GetMethod(get ? "Get" : "Set")!);
        yield return new CodeInstruction(OpCodes.Ret);
    }

    private static void FieldsOn(Type type, string names)
    {
        var transpiler = new HarmonyMethod(typeof(MobDrawNative), nameof(FieldBody));
        foreach (var name in names.Split(' '))
            foreach (var method in type.GetProperty(name)!.GetAccessors(true))
                patches.Patch(method, transpiler: transpiler);
    }

    private static void Replace(Type type, string method, string prefix)
    {
        try { patches.Patch(type.GetMethod(method, Any)!, new HarmonyMethod(typeof(MobDrawNative), prefix)); }
        catch(Exception ex) { throw new InvalidOperationException($"cannot install fixture for {type.Name}.{method}",ex); }
    }

    internal static void Install()
    {
        FieldsOn(typeof(Entity), "cx cy xr yr spr dx dy bdx bdy dir life maxLife hasGravity visible destroyed onDieDone isOnScreen isOutOfGame lastOutOfGame _level fallStartY easeSpritePos lastSprX lastSprY");
        FieldsOn(typeof(Mob), "hidden queuedSkill queuedOldSkill aTarget nemesisTarget");
        FieldsOn(typeof(dc.libs.heaps.slib.HSprite), "destroyed");
        FieldsOn(typeof(Sprite), "x y visible parent matA matB matC matD absX absY posChanged");
        FieldsOn(typeof(dc.h2d.Drawable), "shaders color");
        FieldsOn(typeof(ShaderList), "next s");
        FieldsOn(typeof(Shader), "priority instance constBits");
        FieldsOn(typeof(DynamicShader), "values");
        FieldsOn(typeof(Vector), "x y z w");
        StubConstructor(typeof(SharedShader), nameof(NewShared));
        StubConstructor(typeof(Vector), nameof(Skip));
        StubConstructor(typeof(DynamicShader), nameof(NewShader));
        StubConstructor(typeof(ShaderList), nameof(NewList));
        Replace(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(ShaderString));
        Replace(typeof(dc.hl.types.ArrayDyn), "setDyn", nameof(SetParameter));
        Replace(typeof(dc.h2d.Drawable), "removeShader", nameof(RemoveShader));
        if (Sync.GetMethod("EndMobDraw", Any) != null)
            Replace(Sync, "EndMobDraw", nameof(EndFault));
        FieldsOn(typeof(dc.libs.Process), "ftime");
        FieldsOn(typeof(dc.pr.Level), "accu");
        FieldsOn(typeof(dc.tool.skill.OldSkill), "owner id");
        FieldsOn(typeof(dc.tool.skill.Skill), "owner id");
        Replace(typeof(Boot), "add_render", nameof(AddRender));
        Replace(typeof(Boot), "remove_render", nameof(RemoveRender));
        Replace(typeof(Entity), "setPosCase", nameof(Case));
        Replace(typeof(Entity), "setPosPixel", nameof(Pixel));
        Replace(typeof(Entity), "getAllAffects", nameof(Skip));
        Replace(typeof(Sprite), "syncPos", nameof(SyncMatrix));
        Replace(typeof(Mob), "setAttackTarget", nameof(SetTarget));
        Replace(typeof(Mob), "setNemesisTarget", nameof(SetNemesis));
        Replace(typeof(Mob), "getChargingOldSkill", nameof(Skip));
        Replace(typeof(Mob), "getChargingNewSkill", nameof(Skip));
        var bosses = Sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!;
        Replace(bosses, "IsBossMob", nameof(IsBoss));
        Replace(Sync, "GetClientInterpolationAlpha", nameof(Alpha));
        Replace(Sync, "IsClientVerticalSyncEnabled", nameof(Vertical));
        Replace(Sync, "IsSyncMob", nameof(Yes));
        Replace(Sync, "HasValidLivingPlayerCombatTarget", nameof(Yes));
        Replace(Sync, "BuildMobStateTypeSignature", nameof(Empty));
        Replace(Sync, "BuildHostMobStatePayload", nameof(Empty));
        InstallCache();
    }

    private static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void StubConstructor(Type type, string prefix) =>
        patches.Patch(type.GetConstructors()[0], new HarmonyMethod(typeof(MobDrawNative), prefix));
    public static bool ShaderString(string __0, ref dc.String __result)
    {
        if (__0.StartsWith("shader.", StringComparison.Ordinal) || __0.StartsWith("h3d.shader.", StringComparison.Ordinal)) { __result = Blank<dc.String>(); names.Add(__result, new Name(__0)); return false; }
        if (!__0.StartsWith("oy4:namey25:TwinCells.MobVertexOffset", StringComparison.Ordinal)) return true;
        MobVertexProgram.Verify(__0);
        __result = Blank<dc.String>();
        return false;
    }
    public static bool NewShader(DynamicShader __instance, SharedShader __0)
    {
        __instance.values = Blank<dc.hl.types.ArrayDyn>();
        __instance.shader = __0;
        __0.instanceCache ??= Blank<dc.haxe.ds.IntMap>();
        var instances = maps.GetOrCreateValue(__0.instanceCache);
        if (!instances.TryGetValue(0,out var instance)) instances[0] = instance = NewInstance();
        __instance.instance = (ShaderInstance)instance;
        return false;
    }
    public static bool NewList(ShaderList __instance, Shader __0, ShaderList __1)
    {
        __instance.s = __0;
        __instance.next = __1;
        return false;
    }
    public static bool SetParameter(dc.hl.types.ArrayDyn __instance, int __0, object __1)
    {
        if (__0 != 0) throw new InvalidOperationException("unexpected shader parameter slot");
        Uniform = (Vector)__1;
        uniforms.AddOrUpdate(__instance, Uniform);
        return false;
    }
    public static bool RemoveShader(dc.h2d.Drawable __instance, Shader __0, ref bool __result)
    {
        ShaderList? previous = null;
        for (var n = __instance.shaders; n != null; n = n.next)
        {
            if (ReferenceEquals(n.s, __0))
            {
                if (previous == null) __instance.shaders = n.next; else previous.next = n.next;
                __result = true;
                break;
            }
            previous = n;
        }
        return false;
    }
    internal static (double x, double y) Submit(dc.h2d.Drawable body)
    {
        double x = body.absX, y = body.absY;
        for (var n = body.shaders; n != null; n = n.next)
            if (n.s is DynamicShader shader && uniforms.TryGetValue(shader.values, out var offset))
            {
                if (offset.z != 0 || offset.w != 0) throw new InvalidOperationException("changed vertex Z/W");
                x += offset.x; y += offset.y;
            }
        return (x, y);
    }

    // RenderContext.hx:393-421 compares the live chains, then retains the base node
    // and its aliased tail. Shader constants, hasUVPos and killAlpha stay fixed here.
    internal sealed class CachedRenderContext
    {
        private readonly ShaderList baseShaders = new(Blank<Shader>(), null);
        private bool relative;
        private int offsetInstance; // AllocParam.instance is one-based, including Base2d.
        internal int ProgramBuilds { get; private set; }

        internal (double x, double y) Submit(dc.h2d.Drawable body, bool isRelative)
        {
            var current = body.shaders;
            var cached = baseShaders.next;
            bool compile = isRelative != relative;
            bool rebind = false;
            while (current != null && cached != null)
            {
                compile |= !ReferenceEquals(current.s.instance, cached.s.instance);
                rebind |= !ReferenceEquals(current.s, cached.s);
                current = current.next;
                cached = cached.next;
            }
            if (compile || current != null || cached != null)
            {
                baseShaders.next = body.shaders;
                relative = isRelative;
                ProgramBuilds++;
                offsetInstance = 0;
                int instance = 1;
                for (var n = baseShaders; n != null; n = n.next, instance++)
                    if (n.s is DynamicShader shader && uniforms.TryGetValue(shader.values, out _))
                        offsetInstance = instance;
            }
            else if (rebind) baseShaders.next = body.shaders;

            // ShaderManager.hx:233 looks up the compiled parameter's instance in the
            // retained chain on every upload, even when beginDraw reused the program.
            if (offsetInstance == 0) return (body.absX, body.absY);
            var provider = baseShaders;
            for (int i = 1; i < offsetInstance; i++) provider = provider?.next;
            if (provider == null)
                throw new InvalidOperationException($"fillParams NullCheck at cached shader instance {offsetInstance}, program builds={ProgramBuilds}");
            if (provider.s is not DynamicShader offsetShader || !uniforms.TryGetValue(offsetShader.values, out var offset))
                throw new InvalidOperationException($"wrong fillParams provider at cached shader instance {offsetInstance}");
            return (body.absX + offset.x, body.absY + offset.y);
        }
    }

    public static void EndFault()
    {
        if (FailEnd) throw new InvalidOperationException("injected EndMobDraw failure");
    }
    public static bool Skip() => false;
    public static bool IsBoss(ref bool __result) { __result = Boss; return false; }
    public static bool Yes(ref bool __result) { __result = true; return false; }
    public static bool Alpha(ref double __result) { __result = InterpolationAlpha; return false; }
    public static bool Vertical(ref bool __result) { __result = VerticalSync; return false; }
    public static bool AddRender(Boot.hook_render __0) { Render += __0; return false; }
    public static bool RemoveRender(Boot.hook_render __0) { Render -= __0; return false; }
    public static bool Empty(ref string __result) { __result = ""; return false; }
    public static bool SetTarget(Mob __instance, Entity __0) { __instance.aTarget = __0; return false; }
    public static bool SetNemesis(Mob __instance, Entity __0) { __instance.nemesisTarget = __0; return false; }

    public static bool Case(Entity __instance, int __0, int __1, double? __2, double? __3)
    {
        if (FailPlacement) throw new InvalidOperationException("placement");
        __instance.cx = __0; __instance.cy = __1;
        __instance.xr = __2 ?? .5; __instance.yr = __3 ?? 1;
        UpdateLastSprPos(__instance);
        if (__instance.easeSpritePos && __instance.spr is {} sprite)
        {
            sprite.x = __instance.lastSprX;
            sprite.y = __instance.lastSprY;
            sprite.posChanged = true;
        }
        return false;
    }
    public static bool Pixel(Entity __instance, double __0, double __1)
    {
        int cx = (int)(__0 / 24), cy = (int)(__1 / 24);
        return Case(__instance, cx, cy, (__0 - cx * 24) / 24, (__1 - cy * 24) / 24);
    }

    internal static (double x, double y) Foot(Entity entity) =>
        ((entity.cx + entity.xr) * 24, (entity.cy + entity.yr) * 24);

    private static (double x, double y) SpriteFoot(Entity entity)
    {
        var (x, y) = Foot(entity);
        return slots.TryGetValue(entity, out var slot) ? (x * slot.ScaleX + slot.ShiftX, y * slot.ScaleY + slot.ShiftY) : (x, y);
    }

    private static void UpdateLastSprPos(Entity entity) => (entity.lastSprX, entity.lastSprY) = SpriteFoot(entity);

    internal static void NativeStep(Entity entity, double dx, double dy, bool updateLast = true)
    {
        if (updateLast) UpdateLastSprPos(entity);
        var (x, y) = Foot(entity);
        x += dx; y += dy;
        entity.cx = (int)(x / 24); entity.cy = (int)(y / 24);
        entity.xr = (x - entity.cx * 24) / 24;
        entity.yr = (y - entity.cy * 24) / 24;
    }

    internal static void SpriteUpdate(Entity entity)
    {
        if (entity.spr is not {} sprite) return;
        var (x, y) = SpriteFoot(entity);
        if (entity.easeSpritePos)
        {
            double a = (entity._level?.accu ?? 0) * .5;
            x = entity.lastSprX + (x - entity.lastSprX) * a;
            y = entity.lastSprY + (y - entity.lastSprY) * a;
        }
        sprite.x = Math.Floor(x + .5);
        sprite.y = Math.Floor(y + .5);
        sprite.posChanged = true;
    }

    internal static void FaultUniform(dc.h2d.Drawable body)
    {
        for (var n = body.shaders; n != null; n = n.next)
            if (n.s is DynamicShader shader && uniforms.TryGetValue(shader.values, out var offset))
            {
                Uniform = offset;
                return;
            }
    }
    public static bool SyncMatrix(Sprite __instance)
    {
        if (!__instance.posChanged) return false;
        var p = __instance.parent;
        Fields<double>.Store(__instance, p == null ? __instance.x : p.absX + p.matA * __instance.x + p.matC * __instance.y, "absX");
        Fields<double>.Store(__instance, p == null ? __instance.y : p.absY + p.matB * __instance.x + p.matD * __instance.y, "absY");
        __instance.posChanged = false;
        return false;
    }
}
