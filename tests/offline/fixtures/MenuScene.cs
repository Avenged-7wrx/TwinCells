// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// Managed doubles for the game objects behind the co-op menus. The h2d tree, texts, the window, the controls and the
// game's exclusive controller list are plain values here. The pages, layouts, closures and the selection are the DLL's own.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.Tools;
using HarmonyLib;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;
using Obj = dc.h2d.Object;

public static class MenuScene
{
    internal const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    internal static readonly Harmony Hooks = new("TwinCells.Offline.MenuScene");
    private static readonly ConditionalWeakTable<object, Dictionary<string, object?>> bag = new();
    private static readonly ConditionalWeakTable<object, List<Obj>> children = new();
    private static nint address = 0x1000;
    private static readonly HashSet<MethodBase> patched = new();

    internal static T Blank<T>() where T : class
    {
        var o = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(o);
        return o;
    }

    // The mod compares native identities, so every double gets its own address.
    internal static void Born(object proxy)
    {
        var native = Blank<HashlinkObject>();
        AccessTools.Field(typeof(HashlinkObj), "<HashlinkPointer>k__BackingField").SetValue(native, address += 16);
        AccessTools.Field(typeof(HaxeProxyBase), "<HashlinkObj>k__BackingField").SetValue(proxy, native);
    }

    internal static T New<T>() where T : class
    {
        var o = Blank<T>();
        Born(o);
        return o;
    }

    internal static object? Peek(object o, string name) => bag.GetOrCreateValue(o).GetValueOrDefault(name);
    internal static void Put(object o, string name, object? value) => bag.GetOrCreateValue(o)[name] = value;
    internal static List<Obj> Kids(Obj o) => children.GetOrCreateValue(o);
    internal static double Number(object o, string name, double missing = 0) => Peek(o, name) is { } v ? Convert.ToDouble(v) : missing;
    internal static bool Visible(Obj o)
    {
        for (Obj? at = o; at != null; at = Peek(at, "parent") as Obj)
            if (Peek(at, "visible") is false) return false;
        return true;
    }
    internal static bool Under(Obj o, Obj top)
    {
        for (Obj? at = o; at != null; at = Peek(at, "parent") as Obj)
            if (ReferenceEquals(at, top)) return true;
        return false;
    }

    private static object? Missing(string name) => name is "visible" ? true : name is "scaleX" or "scaleY" or "alpha" or "customScale" ? 1.0 : null;

    private static bool Get<T>(object? __instance, MethodBase __originalMethod, ref T __result)
    {
        var name = __originalMethod.Name[4..];
        var value = Peek(__instance ?? __originalMethod.DeclaringType!, name) ?? Missing(name);
        __result = value is T typed ? typed : default!;
        return false;
    }

    private static bool Set<T>(object? __instance, MethodBase __originalMethod, T __0)
    {
        Put(__instance ?? __originalMethod.DeclaringType!, __originalMethod.Name[4..], __0);
        return false;
    }

    internal static bool Skip() => false;

    internal static void Prefix(MethodBase? target, string name, Type? owner = null)
    {
        if (target == null) throw new MissingMethodException(name);
        if (!patched.Add(target)) return;
        try { Hooks.Patch(target, new HarmonyMethod((owner ?? typeof(MenuScene)).GetMethod(name, All))); }
        catch (Exception ex) { throw new InvalidOperationException($"{target.DeclaringType}.{target} by {name}", ex); }
    }

    /// <summary>Every declared overload of the names, in the type and its bases.</summary>
    internal static void Methods(Type type, string prefix, params string[] names)
    {
        foreach (var name in names)
        {
            bool found = false;
            for (var at = type; at != null && at != typeof(object); at = at.BaseType)
                foreach (var method in at.GetMethods(All | BindingFlags.DeclaredOnly))
                {
                    if (method.Name != name || method.IsAbstract || method.GetParameters().Any(p => p.ParameterType.IsByRefLike)) continue;
                    found = true;
                    Prefix(method, prefix);
                }
            if (!found) throw new MissingMethodException(type.FullName, name);
        }
    }

    /// <summary>The proxy fields become values in the bag, read and written by name.</summary>
    internal static void Fields(Type type, params string[] names)
    {
        foreach (var name in names)
        {
            bool found = false;
            for (var at = type; at != null && at != typeof(object); at = at.BaseType)
                foreach (var method in at.GetMethods(All | BindingFlags.DeclaredOnly))
                {
                    bool get = method.Name == "get_" + name && method.GetParameters().Length == 0;
                    bool set = method.Name == "set_" + name && method.GetParameters().Length == 1;
                    if (!get && !set) continue;
                    found = true;
                    if (!patched.Add(method)) continue;
                    var kind = get ? method.ReturnType : method.GetParameters()[0].ParameterType;
                    try { Hooks.Patch(method, new HarmonyMethod(typeof(MenuScene).GetMethod(get ? "Get" : "Set", All)!.MakeGenericMethod(kind))); }
                    catch (Exception ex) { throw new InvalidOperationException($"{method.DeclaringType}.{method} ({kind})", ex); }
                }
            if (!found) throw new MissingMemberException(type.FullName, name);
        }
    }

    // ---- scene ----
    private static void Attach(Obj parent, Obj child, int at = -1)
    {
        Detach(child);
        Put(child, "parent", parent);
        if (at < 0 || at > Kids(parent).Count) Kids(parent).Add(child);
        else Kids(parent).Insert(at, child);
    }
    private static void Detach(Obj child)
    {
        if (Peek(child, "parent") is Obj old) Kids(old).Remove(child);
        Put(child, "parent", null);
    }
    private static bool BornObject(Obj __instance, object[] __args)
    {
        Born(__instance);
        if (__args.OfType<Obj>().FirstOrDefault() is { } parent) Attach(parent, __instance);
        if (__instance is dc.h2d.Interactive) { Put(__instance, "w", __args[0]); Put(__instance, "h", __args[1]); }
        return false;
    }
    private static bool BornProcess(object __instance, object[] __args)
    {
        Born(__instance);
        Put(__instance, "parent", __args[0]);
        return false;
    }
    private static bool Rooted(object __instance) { Put(__instance, "root", new dc.h2d.Layers(null)); return false; }
    private static bool AddChild(Obj __instance, Obj __0) { if (__0 != null) Attach(__instance, __0); return false; }
    private static bool AddChildAt(Obj __instance, Obj __0, int __1) { Attach(__instance, __0, __1); return false; }
    private static bool RemoveChild(Obj __0) { if (__0 != null) Detach(__0); return false; }
    private static bool RemoveChildren(Obj __instance) { foreach (var x in Kids(__instance).ToArray()) Detach(x); return false; }
    private static bool Remove(Obj __instance) { Detach(__instance); return false; }
    private static bool Clear(Obj __instance) { Drawn(__instance).Clear(); return false; }
    internal static List<(int Color, double W, double H)> Drawn(Obj g)
    {
        if (Peek(g, "drawn") is not List<(int, double, double)> list) Put(g, "drawn", list = new());
        return list;
    }

    // ---- texts ----
    internal static double CharWidth = 7, LineHeight = 16, TextUnit = 1;
    // The game picks the font in onResize, so a text keeps its size until then.
    internal static bool TextSizeOnResize;
    internal static string Words(dc.String? s) => s == null ? "" : Peek(s, "value") as string ?? "";
    private static bool Haxe(string __0, ref dc.String __result) { __result = New<dc.String>(); Put(__result, "value", __0); return false; }
    private static bool Spoken(object __instance, ref string __result)
    {
        if (__instance is not dc.String s) return true;
        __result = Words(s);
        return false;
    }
    private static bool SetText(object __instance, dc.String __0) { Put(__instance, "text", Words(__0)); return false; }
    private static bool Fit(object __instance)
    {
        double k = Number(__instance, "customScale", 1);
        Put(__instance, "scaleX", k);
        Put(__instance, "scaleY", k);
        if (TextSizeOnResize) Put(__instance, "unit", TextUnit);
        return false;
    }
    internal static int Wide(dc.h2d.Text t) => (int)((Peek(t, "text") as string ?? "").Length * CharWidth * Number(t, "unit", TextUnit));
    internal static int High(dc.h2d.Text t) => (int)(LineHeight * Number(t, "unit", TextUnit));
    private static bool WideOf(dc.h2d.Text __instance, ref int __result) { __result = Wide(__instance); return false; }
    private static bool HighOf(dc.h2d.Text __instance, ref int __result) { __result = High(__instance); return false; }
    private static bool Localized(string __0, ref string __result) { __result = Texts.GetValueOrDefault(__0, __0); return false; }
    internal static readonly Dictionary<string, string> Texts = new();

    // ---- controls ----
    internal static readonly HashSet<int> Keys = new(), KeyPresses = new(), Pads = new(), PadPresses = new();
    internal static readonly dc.tool.Controller Controller = New<dc.tool.Controller>();
    internal static readonly List<dc.tool.ControllerAccess> Exclusive = new();
    internal static readonly dc.tool.ControllerAccess Title = New<dc.tool.ControllerAccess>();
    internal static int MouseX, MouseY, Width = 1920, Height = 1080;
    private static bool MouseXOf(ref int __result) { __result = MouseX; return false; }
    private static bool MouseYOf(ref int __result) { __result = MouseY; return false; }
    private static bool WidthOf(ref int __result) { __result = Width; return false; }
    private static bool HeightOf(ref int __result) { __result = Height; return false; }
    private static bool PadDown(int __0, ref bool __result) { __result = Pads.Contains(__0); return false; }
    private static bool PadPressed(int __0, ref bool __result) { __result = PadPresses.Contains(__0); return false; }
    private static dc.tool.BindingProfiles bindings = null!;
    private static bool Bindings(ref dc.tool.BindingProfiles __result) { __result = bindings; return false; }
    private static bool Access(dc.String __0, bool? __1, ref dc.tool.ControllerAccess __result)
    {
        __result = New<dc.tool.ControllerAccess>();
        var id = New<dc.String>();
        Put(id, "value", Words(__0) + Exclusive.Count);
        Put(__result, "id", id);
        Put(__result, "parent", Controller);
        Put(__result, "manualLock", false);
        if (__1 == true) { Exclusive.Add(__result); Put(Controller, "exclusiveId", id); }
        Put(Controller, "suspendTimer", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + 0.1);
        return false;
    }
    // ControllerAccess.dispose and Graphics.beginFill take a ref struct, which has no detour. The mod's own calls are
    // redirected here instead.
    internal static void Dispose(dc.tool.ControllerAccess access)
    {
        Exclusive.Remove(access);
        Put(Controller, "exclusiveId", Exclusive.Count > 0 ? Peek(Exclusive[^1], "id") : null);
    }
    private static void Disposed(dc.tool.ControllerAccess access, Ref<bool> keepTimer) => Dispose(access);
    private static void Filled(dc.h2d.Graphics g, Ref<int> color, Ref<double> alpha) { }
    internal static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> code)
    {
        foreach (var op in code)
        {
            var target = op.operand is not MethodInfo method ? null
                : method.Name == "dispose" && method.DeclaringType == typeof(dc.tool.ControllerAccess) ? nameof(Disposed)
                : method.Name == "beginFill" && method.DeclaringType == typeof(dc.h2d.Graphics) ? nameof(Filled) : null;
            if (target != null) (op.opcode, op.operand) = (System.Reflection.Emit.OpCodes.Call, typeof(MenuScene).GetMethod(target, All)!);
            yield return op;
        }
    }
    /// <summary>Whether the title menu under the page would react to its controls.</summary>
    internal static bool TitleHasControls => Peek(Controller, "exclusiveId") == null;

    private static dc.hl.types.ArrayBytes_Int Bound(Dictionary<int, int> codes)
    {
        var bytes = Marshal.AllocHGlobal(40 * 4);
        for (int i = 0; i < 40; i++) Marshal.WriteInt32(bytes, i * 4, codes.GetValueOrDefault(i, -1));
        var array = New<dc.hl.types.ArrayBytes_Int>();
        Put(array, "length", 40);
        Put(array, "bytes", bytes);
        return array;
    }

    internal static bool SetVisible(Obj __instance, bool __0) { Put(__instance, "visible", __0); return false; }
    internal static void Static(Type owner, string name, object value) { Fields(owner, name); Put(owner, name, value); }

    internal static void Install()
    {
        foreach (var type in new[] { typeof(Obj), typeof(dc.h2d.Graphics), typeof(dc.h2d.Interactive), typeof(dc.h2d.Layers), typeof(dc.h2d.Flow) })
            Prefix(type.GetConstructors().Single(c => c.GetParameters().Length > 0 && c.GetParameters().Any(p => p.ParameterType == typeof(Obj))), nameof(BornObject));
        Prefix(typeof(dc.ui.Process).GetConstructors().Single(c => c.GetParameters().Length == 1), nameof(BornProcess));
        Fields(typeof(Obj), "x", "y", "scaleX", "scaleY", "visible", "posChanged", "parent", "alpha");
        Fields(typeof(dc.h2d.Interactive), "onOver", "onOut", "onClick");
        Fields(typeof(dc.libs.Process), "root", "parent", "destroyed", "tmod");
        foreach (var type in new[] { typeof(Obj), typeof(dc.h2d.Layers), typeof(dc.h2d.Flow) })
        {
            Methods(type, nameof(AddChild), "addChild");
            Methods(type, nameof(AddChildAt), "addChildAt");
            Methods(type, nameof(RemoveChild), "removeChild");
            Methods(type, nameof(RemoveChildren), "removeChildren");
            Methods(type, nameof(Remove), "remove");
        }
        Methods(typeof(dc.h2d.Layers), nameof(Skip), "under");
        Methods(typeof(Obj), nameof(Skip), "getChildIndex");
        Methods(typeof(dc.h2d.Graphics), nameof(Clear), "clear");
        Methods(typeof(dc.h2d.Graphics), nameof(Skip), "drawRect", "endFill");
        Methods(typeof(dc.h2d.Flow), nameof(Skip), "set_isVertical", "set_verticalAlign", "set_horizontalAlign");
        Methods(typeof(dc.libs.Process), nameof(Rooted), "createRoot");
        Methods(typeof(dc.ui.Process), nameof(Skip), "onResize", "onDispose", "update", "postUpdate");
        Prefix(typeof(dc.h2d.FlowAlign.Middle).GetConstructors()[0], nameof(Skip));
        Prefix(typeof(dc.h2d.FlowAlign.Right).GetConstructors()[0], nameof(Skip));

        Prefix(typeof(ModCore.Utilities.StringUtils).GetMethod("AsHaxeString", new[] { typeof(string) }), nameof(Haxe));
        Prefix(typeof(HaxeProxyBase).GetMethod("ToString", Type.EmptyTypes), nameof(Spoken));
        Fields(typeof(dc.ui.Text), "customScale", "textColor");
        Methods(typeof(dc.ui.Text), nameof(SetText), "set_text");
        Methods(typeof(dc.ui.Text), nameof(Fit), "onResize", "autoCharset");
        Methods(typeof(dc.h2d.Text), nameof(WideOf), "get_textWidth");
        Methods(typeof(dc.h2d.Text), nameof(HighOf), "get_textHeight");
        var assets = New<dc._Assets>();
        Static(typeof(dc.Assets), "Class", assets);
        Fields(typeof(dc._Assets), "makeText");
        Put(assets, "makeText", new HlFunc<dc.ui.Text, dc.String, int?, bool?, Obj>((text, color, big, parent) =>
        {
            var t = New<dc.ui.Text>();
            Put(t, "text", Words(text));
            Put(t, "textColor", color ?? 0);
            if (parent != null) Attach(parent, t);
            return t;
        }));
        typeof(ModCore.Module<ModCore.Modules.GetText>).GetField("instance", All)!.SetValue(null, Blank<ModCore.Modules.GetText>());
        Prefix(typeof(ModCore.Modules.GetText).GetMethod("GetString", All, null, new[] { typeof(string) }, null), nameof(Localized));

        var window = New<dc.hxd.Window>();
        var windowClass = New<dc.hxd._Window>();
        Static(typeof(dc.hxd.Window), "Class", windowClass);
        Fields(typeof(dc.hxd._Window), "getInstance");
        Put(windowClass, "getInstance", new HlFunc<dc.hxd.Window>(() => window));
        Methods(typeof(dc.hxd.Window), nameof(WidthOf), "get_width");
        Methods(typeof(dc.hxd.Window), nameof(HeightOf), "get_height");
        Methods(typeof(dc.hxd.Window), nameof(MouseXOf), "get_mouseX");
        Methods(typeof(dc.hxd.Window), nameof(MouseYOf), "get_mouseY");
        Fields(typeof(dc.hxd.Window), "window", "fullScreenMode");

        var key = New<dc.hxd._Key>();
        Static(typeof(dc.hxd.Key), "Class", key);
        Fields(typeof(dc.hxd._Key), "isDown", "isPressed");
        Put(key, "isDown", new HlFunc<bool, int>(Keys.Contains));
        Put(key, "isPressed", new HlFunc<bool, int>(KeyPresses.Contains));
        Fields(typeof(dc.tool.Controller), "mode", "isLocked", "exclusiveId", "suspendTimer", "mainMode");
        Fields(typeof(dc.tool.ControllerAccess), "parent", "id", "manualLock");
        Fields(typeof(dc.tool.BindingProfiles), "padA", "padB", "padC", "primary", "secondary", "third");
        Fields(typeof(dc.hl.types.ArrayBytes_Int), "length", "bytes");
        Methods(typeof(dc.tool.Controller), nameof(PadDown), "padIsDown");
        Methods(typeof(dc.tool.Controller), nameof(PadPressed), "padIsPressed");
        Methods(typeof(dc.tool.Controller), nameof(Bindings), "get_bindings");
        Methods(typeof(dc.tool.Controller), nameof(Access), "createAccess");
        // The game's defaults (Options.configController): 10 up, 11 left, 12 down, 13 right, 14 confirm, 16 cancel, 20 copy, 21 delete.
        bindings = New<dc.tool.BindingProfiles>();
        Put(bindings, "padA", Bound(new() { [14] = 0, [16] = 1, [20] = 2, [21] = 3 }));
        Put(bindings, "padB", Bound(new()));
        Put(bindings, "padC", Bound(new()));
        Put(bindings, "primary", Bound(new() { [10] = 87, [11] = 65, [12] = 83, [13] = 68, [14] = 32, [16] = 27, [20] = 88, [21] = 89 }));
        Put(bindings, "secondary", Bound(new() { [10] = 38, [11] = 37, [12] = 40, [13] = 39, [14] = 13 }));
        Put(bindings, "third", Bound(new()));
        Put(Controller, "mode", 3);
        Put(Controller, "isLocked", false);
        var titleId = New<dc.String>();
        Put(titleId, "value", "titleScreen");
        Put(Title, "id", titleId);
        Put(Title, "parent", Controller);
        var controllerClass = New<dc.tool._Controller>();
        Static(typeof(dc.tool.Controller), "Class", controllerClass);
        Fields(typeof(dc.tool._Controller), "ENABLE_KEY");
        Put(controllerClass, "ENABLE_KEY", 1);
        var bootClass = New<dc._Boot>();
        Static(typeof(dc.Boot), "Class", bootClass);
        Fields(typeof(dc._Boot), "ME");
        var boot = New<dc.Boot>();
        Put(bootClass, "ME", boot);
        Fields(typeof(dc.Boot), "controller");
        Put(boot, "controller", Controller);
    }
}
