// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// C55. The partner's HP plate at 1080p, 1440p and 4K, on the plate and panel code of the built DLL. ui.Text.onResize picks
// 18, 24 or 36 px there (it reads Main.pixelScale, 3, 4 and 6). The plate must be the 1080p plate, enlarged by that factor.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HarmonyLib;
using HaxeProxy.Runtime;
using Obj = dc.h2d.Object;
using S = MenuScene;

public static class PartyHudScaleChecks
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static int checks, failures;
    static dc.Main main = null!;
    static MultiplayerUI ui = null!;
    static dc.ui.HUD hud = null!;

    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
    }
    static bool Skip() => false;
    static bool Color(ref object __result) { __result = 0xFFFFFF; return false; }
    static bool Label(ref string __result) { __result = "Partner"; return false; }
    static void Redirect(MethodInfo method) => S.Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(MenuScene), nameof(MenuScene.Redirect)));

    // The font of the raw U16 record: 22 px high and 9.5 px a character at 18 px.
    static void Screen(double pixelScale)
    {
        S.Put(main, "pixelScale", pixelScale);
        S.TextUnit = (pixelScale < 3 ? 12 : pixelScale < 4 ? 18 : pixelScale < 6 ? 24 : 36) / 18.0;
    }

    static void Install()
    {
        S.Install();
        S.CharWidth = 9.5;
        S.LineHeight = 22;
        S.TextSizeOnResize = true;
        var mains = S.New<dc._Main>();
        S.Static(typeof(dc.Main), "Class", mains);
        S.Fields(typeof(dc._Main), "ME");
        main = S.New<dc.Main>();
        S.Put(mains, "ME", main);
        S.Fields(typeof(dc.Main), "pixelScale", "options");
        var boxes = S.New<dc.ui._FlowBox>();
        S.Static(typeof(dc.ui.FlowBox), "Class", boxes);
        S.Fields(typeof(dc.ui._FlowBox), "createBoxValidation");
        S.Fields(typeof(dc.ui.FlowBox), "box");
        S.Fields(typeof(dc.h2d.Flow), "isVertical");
        S.Put(boxes, "createBoxValidation", new HlFunc<dc.ui.FlowBox, Obj, Ref<double>, Ref<double>, Ref<bool>, bool?>((_, _, _, _, _) =>
        {
            var box = S.New<dc.ui.FlowBox>();
            S.Put(box, "box", S.New<dc.ui.UIBox>());
            return box;
        }));
        var texts = S.New<dc.ui._Text>();
        S.Static(typeof(dc.ui.Text), "Class", texts);
        S.Fields(typeof(dc.ui._Text), "COLORS");
        S.Put(texts, "COLORS", S.New<dc.haxe.ds.StringMap>());
        S.Prefix(typeof(dc.haxe.ds.StringMap).GetMethod("get", All, null, new[] { typeof(dc.String) }, null), nameof(Color), typeof(PartyHudScaleChecks));
        S.Prefix(typeof(dc.h2d.FlowAlign.Top).GetConstructors()[0], nameof(MenuScene.Skip));
        S.Methods(typeof(dc.ui.Text), nameof(MenuScene.Skip), "set_textColor");
        S.Methods(typeof(dc.h2d.Flow), nameof(MenuScene.Skip), "set_needReflow");
        S.Methods(typeof(Obj), nameof(MenuScene.SetVisible), "set_visible");
        S.Fields(typeof(dc.ui.HUD), "topRightFlowT");
        S.Prefix(typeof(DeadCellsMultiplayerMod.ModEntry).GetMethod("GetClientLabel", All), nameof(Label), typeof(PartyHudScaleChecks));
        Redirect(typeof(MultiplayerUI).GetMethod("DrawPartyChip", All)!);
        Redirect(typeof(CoopPartyHudPatch).GetMethod("Rect", All)!);
        hud = S.New<dc.ui.HUD>();
        S.Put(hud, "topRightFlowT", S.New<dc.h2d.Flow>());
        ui = S.Blank<MultiplayerUI>();

        // The bindings of CoopPartyHudPatch.Install without its hooks.
        var part = typeof(CoopPartyHudPatch);
        void Bind(string field, Delegate value) => part.GetField(field, All)!.SetValue(null, value);
        Bind("SlotIndexOf", (Func<object, int>)(x => ((MultiplayerUI.LifeSlot)x).SlotIndex));
        Bind("ContainerOf", (Func<object, object?>)(x => ((MultiplayerUI.LifeSlot)x).Container));
        Bind("PanelOf", (Func<object, object?>)(x => ((MultiplayerUI.LifeSlot)x).LabelBox));
        Bind("ChipOf", (Func<object, object?>)(x => ((MultiplayerUI.LifeSlot)x).ChipGraphics));
        Bind("LabelOf", (Func<object, object?>)(x => ((MultiplayerUI.LifeSlot)x).LabelText));
        Bind("StatusOf", (Func<object, object?>)(x => ((MultiplayerUI.LifeSlot)x).StatusText));
        Bind("TextWidth", (Func<dc.h2d.Text, int>)S.Wide);
        Bind("TextHeight", (Func<dc.h2d.Text, int>)S.High);
        part.GetMethod("BindMakeText", All)!.Invoke(null, null);
        part.GetField("Published", All)!.SetValue(null, true);
    }

    static object? Part(string name, params object?[] args)
    {
        var method = typeof(CoopPartyHudPatch).GetMethod(name, All)!;
        return method.Invoke(null, method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray());
    }

    readonly record struct Box(double X, double Y, double W, double H)
    {
        internal Box By(double k) => new(X * k, Y * k, W * k, H * k);
        internal bool Near(Box o) => Math.Abs(X - o.X) < 1.01 && Math.Abs(Y - o.Y) < 1.01 && Math.Abs(W - o.W) < 1.01 && Math.Abs(H - o.H) < 1.01;
        public override string ToString() => FormattableString.Invariant($"{X:0.#},{Y:0.#} {W:0.#}x{H:0.#}");
    }
    static Box Of(dc.ui.Text t) => new(S.Number(t, "x"), S.Number(t, "y"), S.Wide(t) * S.Number(t, "scaleX", 1), S.High(t) * S.Number(t, "scaleY", 1));

    static object PanelOf(MultiplayerUI.LifeSlot slot)
    {
        var table = typeof(CoopPartyHudPatch).GetField("Panels", All)!.GetValue(null)!;
        var args = new object?[] { slot, null };
        table.GetType().GetMethod("TryGetValue")!.Invoke(table, args);
        return args[1]!;
    }
    static T Read<T>(object panel, string field) => (T)panel.GetType().GetField(field, All)!.GetValue(panel)!;

    static Dictionary<string, Box> Plate(MultiplayerUI.LifeSlot slot)
    {
        var chip = slot.ChipGraphics!;
        return new() { ["plate"] = new Box(0, 0, 300 * S.Number(chip, "scaleX", 1), 42 * S.Number(chip, "scaleY", 1)), ["name"] = Of(slot.LabelText!), ["percent"] = Of(slot.StatusText!) };
    }
    static Dictionary<string, Box> Full(object panel)
    {
        var g = Read<dc.h2d.Graphics>(panel, "G");
        var all = new Dictionary<string, Box>
        {
            ["panel"] = new(0, 0, Read<double>(panel, "Width") * S.Number(g, "scaleX", 1), CoopPartyHudRules.PanelHeight * S.Number(g, "scaleY", 1)),
            ["name"] = Of(Read<dc.ui.Text>(panel, "Name")), ["hp"] = Of(Read<dc.ui.Text>(panel, "Hp"))
        };
        var stats = Read<dc.ui.Text[]>(panel, "Stat");
        for (int i = 0; i < 3; i++) all["stat" + i] = Of(stats[i]);
        return all;
    }
    static MultiplayerUI.LifeSlot Build()
    {
        var slot = ui.initkingLife(hud, 0, S.New<dc.ui.hud.LifeBar>());
        MultiplayerUI.UpdateSlotLabel(slot, "Beheaded");
        MultiplayerUI.UpdateLifeBar(slot, 245, 310, 245, 0, 0);
        return slot;
    }
    static object Convert(MultiplayerUI.LifeSlot slot)
    {
        Part("AfterInitPlate", slot);
        var panel = PanelOf(slot);
        Part("Label", panel, "Beheaded");
        var stats = Read<dc.ui.Text[]>(panel, "Stat");
        foreach (var text in stats) S.Put(text, "text", "12");
        panel.GetType().GetField("StatsShown", All)!.SetValue(panel, true);
        Part("Life", panel, 245, 310);
        Part("Layout", panel);
        return panel;
    }
    static void Compare(string what, Dictionary<string, Box> now, Dictionary<string, Box> at1080, double k)
    {
        var off = now.Where(x => !x.Value.Near(at1080[x.Key].By(k))).Select(x => $"{x.Key} {x.Value} instead of {at1080[x.Key].By(k)}").ToArray();
        Check(off.Length == 0, $"{what}: the 1080p plate x{k:0.##}" + (off.Length > 0 ? ": " + string.Join("; ", off) : ""));
    }

    // GAMEFIX D7. HUD.onResize #5342: the boss bar is 3/4 of the window wide and centred, its top is the side margin of the HUD. The
    // numbers are the 1280x720 capture of the in-game check: the bar at y 33 to 59, the plate at y 18 to 72 and x 946 to 1246.
    static bool Properties(object __instance, ref dc.h2d.FlowProperties __result)
    {
        if (S.Peek(__instance, "place") is not dc.h2d.FlowProperties place) S.Put(__instance, "place", place = S.New<dc.h2d.FlowProperties>());
        __result = place;
        return false;
    }
    static void BossBar()
    {
        S.Fields(typeof(dc.ui.HUD), "currentBoss", "bossLifebar", "topRightFlow");
        S.Fields(typeof(dc.ui.hud.LifeBar), "curState");
        S.Fields(typeof(dc.ui.hud.State), "outerHei");
        S.Fields(typeof(dc.h2d.FlowProperties), "offsetY");
        S.Prefix(typeof(dc.h2d.Flow).GetMethod("getProperties", All), nameof(Properties), typeof(PartyHudScaleChecks));
        Screen(2);
        var slot = Build();
        var bar = S.New<dc.ui.hud.LifeBar>(); var state = S.New<dc.ui.hud.State>(); var corner = S.New<dc.h2d.Flow>();
        S.Put(state, "outerHei", 26); S.Put(bar, "curState", state); S.Put(bar, "y", 33.0); S.Put(bar, "visible", true); S.Put(corner, "y", 12.0);
        S.Put(hud, "bossLifebar", bar); S.Put(hud, "topRightFlow", corner);
        var keep = typeof(MultiplayerUI).GetMethod("KeepOffBossBar", All);
        double Top()
        {
            keep?.Invoke(null, new object[] { slot, hud });
            return 18 + (S.Peek(slot.Container, "place") is { } place ? S.Number(place, "offsetY") : 0);
        }
        Check(Top() == 18, "boss bar: without a boss the plate stands in its corner");
        S.Put(hud, "currentBoss", S.New<dc.en.Mob>());
        double fight = Top();
        Check(fight >= 59 && fight < 90, $"boss bar: during the fight the plate stands below the bar, which ends at 59 ({fight:0})");
        S.Put(bar, "visible", false);
        Check(Top() == 18, "boss bar: after the fight it goes back");
    }

    public static int Run()
    {
        Install();
        Screen(3);
        var plate = Plate(Build());
        var full = Full(Convert(Build()));
        foreach (var (name, box) in plate.Concat(full.Select(x => new KeyValuePair<string, Box>("panel " + x.Key, x.Value)))) Console.WriteLine($"1080p {name}: {box}");
        // The numbers of the build before the change: 1080p looks the same.
        Compare("1080p, plain plate", plate, new()
        {
            ["plate"] = new(0, 0, 300, 42), ["name"] = new(10.6, 11, 60.8, 17.6), ["percent"] = new(179.6, 13, 16.8, 13.2)
        }, 1);
        Compare("1080p, party panel", full, new()
        {
            ["panel"] = new(0, 0, 300, 56), ["name"] = new(12, 10, 60.8, 17.6), ["hp"] = new(124.5, 32, 51, 13.2),
            ["stat0"] = new(232.1, 11, 13.3, 15.4), ["stat1"] = new(253.4, 11, 13.3, 15.4), ["stat2"] = new(274.7, 11, 13.3, 15.4)
        }, 1);

        foreach (var (screen, pixelScale, k) in new[] { ("720p", 2.0, 1.0), ("1440p", 4.0, 4 / 3.0), ("1600p", 4.25, 4 / 3.0), ("4K", 6.0, 2.0) })
        {
            Screen(pixelScale);
            var built = Build();
            if (screen == "720p")
            {
                // Smaller text in the same plate.
                Check(Plate(built)["plate"] == plate["plate"], "720p, plain plate: not smaller than at 1080p");
                Check(Full(Convert(Build()))["panel"] == full["panel"], "720p, party panel: not smaller than at 1080p");
                continue;
            }
            Compare(screen + ", plain plate", Plate(built), plate, k);
            Compare(screen + ", party panel", Full(Convert(Build())), full, k);
        }

        // The window size changes during a run. Both plates look once a second.
        Screen(3);
        var plain = Build();
        Screen(6);
        MultiplayerUI.UpdateSlotLabel(plain, "Beheaded");
        Check(Plate(plain)["plate"] == plate["plate"], "1080p to 4K in a run, plain plate: not read every frame");
        typeof(MultiplayerUI.LifeSlot).GetField("ScaleCheckAt", All)?.SetValue(plain, 0L);
        MultiplayerUI.UpdateSlotLabel(plain, "Beheaded");
        Compare("1080p to 4K in a run, plain plate", Plate(plain), plate, 2);
        Screen(3);
        var slot = Build();
        var panel = Convert(slot);
        Screen(6);
        panel.GetType().GetField("ColorMs", All)!.SetValue(panel, 0L);
        panel.GetType().GetField("StatsShown", All)!.SetValue(panel, false);
        Part("Label", panel, "Beheaded");
        panel.GetType().GetField("StatsShown", All)!.SetValue(panel, true);
        Part("Layout", panel);
        Compare("1080p to 4K in a run, party panel", Full(panel), full, 2);
        Check(CoopPartyHudPatch.Running, "no fault: the panel was not switched off");

        BossBar();
        var scale = typeof(MultiplayerUI).Assembly.GetType("TwinCells.UI.HudScale")?.GetMethod("For", All);
        double Factor(double pixels) => scale == null ? 1 : (double)scale.Invoke(null, new object[] { pixels })!;
        Check(new[] { 2.0, 3, 3.75, 4, 5.75, 6, 8 }.Select(Factor).SequenceEqual(new[] { 1.0, 1, 1, 24 / 18.0, 24 / 18.0, 2, 2 }), "the factor steps with the font of ui.Text.onResize");
        Console.WriteLine($"PartyHudScale checks={checks} failed={failures}");
        return failures;
    }
}
