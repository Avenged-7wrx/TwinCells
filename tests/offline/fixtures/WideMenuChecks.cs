// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// Use the shipping page builders and the MenuPad drawing doubles, including on an unmodified control DLL.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.Tools;
using HarmonyLib;
using HaxeProxy.Runtime;
using TwinCells.UI;
using Hit = dc.h2d.Interactive;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Obj = dc.h2d.Object;
using S = MenuScene;
using Sprite = dc.libs.heaps.slib.HSprite;

public static partial class MenuPadChecks
{
    readonly record struct Rect(double X, double Y, double W, double H)
    {
        public double Mid => X + W / 2;
        public double MidY => Y + H / 2;
        public bool Contains(double x, double y) => X <= x && x < X + W && Y <= y && y < Y + H;
        public bool Inside(Rect r) => X >= r.X - .001 && Y >= r.Y - .001 && X + W <= r.X + r.W + .001 && Y + H <= r.Y + r.H + .001;
        public bool Matches(Rect r) => Inside(r) && r.Inside(this);
        public override string ToString() => $"{X:R},{Y:R},{W:R},{H:R}";
    }

    // Positions of actual scene objects in window pixels, including the game's translation exactly once.
    static Rect Screen(Obj o, double w, double h, double x = 0, double y = 0)
    {
        for (Obj? p = o; p != null; p = S.Peek(p, "parent") as Obj)
        {
            x += S.Number(p, "x");
            y += S.Number(p, "y");
        }
        return new(x, y, w, h);
    }
    static Rect Target(Hit hit) => Screen(hit, S.Number(hit, "w"), S.Number(hit, "h"));
    static Rect TextBox(dc.ui.Text t) => Screen(t, S.Wide(t) * t.scaleX, S.High(t) * t.scaleY);
    static void EventAt(Hit hit, string name) => ((HlAction<dc.hxd.Event>)S.Peek(hit, name)!).Invoke(null!);
    static List<MenuItem> ActiveItems() =>
        (List<MenuItem>)typeof(MenuFocus).GetProperty("Active", All)!.GetValue(CoopMenuInput.Focus)!;

    // Capture the legacy notice and prompt plates before the fixture skips their native drawing primitives.
    static void Plate(dc.h2d.Graphics __0, double __1, double __2, double __3, double __4) =>
        S.Put(__0, "plate", new Rect(__1, __2, __3, __4));

    static IEnumerable<(Rect Box, int Ink)> Paint(List<Obj> scene)
    {
        foreach (var g in scene.OfType<dc.h2d.Graphics>())
        {
            if (S.Drawn(g) is [var first, ..]) yield return (Screen(g, first.W, first.H), first.Color);
            if (S.Peek(g, "plate") is Rect r) yield return (Screen(g, r.W, r.H, r.X, r.Y), 0);
            if (S.Peek(g, "ring") is (double x, double y, double w, double h)) yield return (Screen(g, w, h, x, y), Selection);
            if (S.Peek(g, "discs") is List<(double X, double Y, double R, int Color)> discs)
                foreach (var d in discs) yield return (Screen(g, 2*d.R, 2*d.R, d.X-d.R, d.Y-d.R), d.Color);
        }
    }

    // Hash unrounded drawing coordinates, sizes, text, colours, scales and pointer bounds in scene order.
    static void Snapshot(string page, List<Obj> scene)
    {
        var s = new StringBuilder();
        foreach (var o in scene)
        {
            s.Append($"{o.GetType().Name} {Screen(o, o.scaleX, o.scaleY)} ");
            if (o is dc.ui.Text t) s.Append($"{TextBox(t)} {t.textColor} {S.Peek(t, "text")}");
            if (o is Hit hit) s.Append(Target(hit));
            if (o is dc.h2d.Graphics g)
            {
                foreach (var part in S.Drawn(g)) s.Append(part);
                s.Append(S.Peek(g, "plate")).Append(S.Peek(g, "ring"));
                if (S.Peek(g, "discs") is List<(double, double, double, int)> discs)
                    foreach (var d in discs) s.Append(d);
            }
            s.Append('\n');
        }
        Console.WriteLine($"SNAP {S.Width}x{S.Height} {page} {scene.Count} {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.ToString())))}");
    }

    static Rect clip;
    static int clicks, marks;
    static void Page(string name, Action show, bool lobby = false, bool plain = false)
    {
        S.MouseX = S.MouseY = 0;
        ConnectionUI.DismissAndHide();
        Frame();
        Open(show, fresh: false);
        S.Put(S.Controller, "suspendTimer", 0.0);
        var focus = CoopMenuInput.Focus;
        focus.Reveal();
        Frame();
        var scene = Shown();
        Snapshot(name, scene);
        var problems = new List<string>();
        var items = ActiveItems();
        var hits = scene.OfType<Hit>().Where(h => S.Peek(h, "onClick") != null).ToList();
        var paint = Paint(scene).ToList();
        bool Center(double x) => Math.Abs(x - clip.Mid) <= .501; // integer left bar when the two bars differ by one
        if (items.Count == 0 || hits.Count != items.Count + 1) problems.Add($"items={items.Count} hits={hits.Count}");
        double width = S.Width - 2*clip.X;
        if (!hits.Select(Target).Any(b => b.X == clip.X && b.Y == clip.Y && b.W == width && b.H == clip.H))
            problems.Add("backdrop");
        if (plain)
        {
            double scale = Math.Clamp(Math.Sqrt(width/1920), .9, 1.15);
            if (Math.Abs(UiScale.GetResolutionScale()-scale) > .000001) problems.Add("visible width scale");
            // The original request and notice cards have a fixed left inset. Only the hub uses a centred cluster.
            if (name == "plain-hub" ? !Center(clip.X + items.OrderByDescending(i => i.Y).First().CenterX)
                : items.Any(i => Math.Abs(i.X - 28*scale) > .001)) problems.Add("panel anchor");
        }
        var texts = scene.OfType<dc.ui.Text>().Where(t => S.Wide(t) > 0).ToArray();
        if (!plain && !texts.Any(t => t.textColor == LobbyUiView.TitleColor && Center(TextBox(t).Mid))) problems.Add("title");
        foreach (var t in texts) if (!TextBox(t).Inside(clip)) problems.Add($"text {S.Peek(t, "text")}");
        if (lobby)
        {
            var heroes = scene.OfType<Sprite>().Select(o => Screen(o, 0, 0)).ToList();
            if (heroes.Count != 2 || !Center(heroes.Average(b => b.X)) || heroes.Any(b => !b.Inside(clip))) problems.Add("heroes");
            if (items.Count(i => i.Site == "color") != 6 || (items.Any(i => i.Site == "code") != (Lobby._menuTransport == Lobby.ConnectionTransport.Steam)))
                problems.Add("colours or code");
        }
        foreach (var item in items)
        {
            var box = Screen(ui.root, item.W, item.H, item.X, item.Y);
            if (!box.Inside(clip)) problems.Add($"outside {item.Key} {box}");
            if (!paint.Any(p => p.Box.Matches(box))) problems.Add($"plate {item.Key}");
            // Route by window pixels. Exclude the full-size background catcher beneath the buttons.
            S.MouseX = (int)box.Mid;
            S.MouseY = (int)box.MidY;
            var at = hits.Where(h => Target(h).W < clip.W && Target(h).Contains(S.MouseX, S.MouseY)).ToList();
            if (!clip.Contains(S.MouseX, S.MouseY) || at.Count != 1 || !Target(at[0]).Matches(box))
            {
                problems.Add($"target {item.Key}");
                continue;
            }
            var hit = at[0];
            // Keep the actual mouse delegate, substituting only the final action (no connections or saves).
            var press = item.Press;
            int fired = 0;
            item.Press = () => fired++;
            try { EventAt(hit, "onClick"); }
            finally { item.Press = press; }
            if (fired != 1) problems.Add($"click {item.Key}"); else clicks++;
            if (S.Peek(hit, "onOver") != null) EventAt(hit, "onOver");
            else focus.Pointer(item); // the code chip has no hover
            focus.Reveal();
            var lit = Paint(Shown()).Where(p => p.Ink is Selection or SelectionOff).ToList();
            bool matches = lit.Any(p => item.Site == "color" ? box.Inside(p.Box) &&
                Math.Abs(p.Box.Mid-box.Mid) < .001 && Math.Abs(p.Box.MidY-box.MidY) < .001 : p.Box.Matches(box));
            if (focus.Selected != item || !matches || lit.Count != 1 || !lit[0].Box.Inside(clip)) problems.Add($"focus {item.Key}"); else marks++;
        }
        if (name == "hub")
        {
            var back = items.OrderByDescending(i => i.Y).First();
            var b = Screen(ui.root, back.W, back.H, back.X, back.Y);
            Console.WriteLine($"HUB {S.Width}x{S.Height} Back={b} center={b.Mid} clip={clip}");
            if (!Center(b.Mid) || !b.Inside(clip)) problems.Add("Back");
            else
            {
                Took();
                EventAt(hits.Single(h => Target(h).Matches(b)), "onClick");
                if (Took() != "ReturnFromMultiplayerHubToTitle") problems.Add("Back callback");
            }
        }
        Check(problems.Count == 0, $"{S.Width}x{S.Height} {name} controls={items.Count} {string.Join(" / ", problems.Take(6))}");
    }

    static void Prompt(bool ok)
    {
        string? closed = null;
        ConnectionUI.ShowTextPrompt("IP address", "10.0.0.17", _ => closed = "OK", () => closed = "Cancel");
        Tap("up");
        var root = (Obj)LobbyUiNative.PromptRoot.GetValue(ui)!;
        var scene = Scene(root).Where(S.Visible).ToList();
        Snapshot(ok ? "entry-OK" : "entry-Cancel", scene);
        var hits = scene.OfType<Hit>().ToList();
        var buttons = hits.Where(h => S.Peek(h, "onClick") != null).OrderBy(h => Target(h).X).ToList();
        var left = Target(buttons.First());
        var right = Target(buttons.Last());
        // The inset field spans the two button plates. The card and the full-size shade each block input below.
        var paint = Paint(scene).Select(p => p.Box).ToArray();
        var hint = scene.OfType<dc.ui.Text>().Single(t => S.Peek(t, "text") as string == LobbyText.Get("padEdit"));
        bool good = hits.Count == 4 && buttons.Count == 2 && buttons.All(h => Target(h).Inside(clip) && paint.Any(b => b.Matches(Target(h)))) &&
            paint.Any(b => b.Inside(clip) && b.Y + b.H <= left.Y && Math.Abs(b.X-left.X) < .001 && Math.Abs(b.X+b.W-right.X-right.W) < .001) &&
            hits.Select(Target).Any(b => b.Matches(new Rect(clip.X, clip.Y, S.Width - 2*clip.X, clip.H))) &&
            scene.OfType<dc.ui.Text>().Where(t => S.Wide(t) > 0).All(t => TextBox(t).Inside(clip)) &&
            Math.Abs(buttons.Average(h => Target(h).Mid) - clip.Mid) <= .501 && Math.Abs(TextBox(hint).Mid - clip.Mid) <= .501 &&
            TextBox(hint).Inside(clip) && hits.Select(Target).Any(b => b.W < clip.W &&
            Math.Abs(b.MidY-clip.MidY) < .001 && Math.Abs(b.Mid-clip.Mid) <= .501 && b.Inside(clip));
        var target = Target(buttons[ok ? 0 : 1]);
        var hit = buttons.Single(h => Target(h).Contains((int)target.Mid, (int)target.MidY));
        EventAt(hit, "onOver");
        good &= Paint(Scene(root).ToList()).Any(p => p.Ink == Selection && p.Box.Matches(target));
        EventAt(hit, "onClick");
        Check(good && closed == (ok ? "OK" : "Cancel") && !ConnectionUI.IsTextPromptOpen(), $"{S.Width}x{S.Height} text entry {closed}, field and pad hint");
    }

    static void DrawPages()
    {
        Lobby._username = "Ann"; Lobby._mpIp = "10.0.0.17"; Lobby._mpPort = 1234;
        Lobby._steamFriendLobbies = new();
        Lobby._menuTransport = Lobby.ConnectionTransport.Lan;
        Lobby._role = NetRole.None;
        Lobby.NetRef = null;
        var options = typeof(Lobby).GetField("_pairOptions", All)!;
        options.SetValue(null, false);
        pairOn = linked = false;
        Layer(false);
        Page("plain-hub", () => Lobby.ShowMultiplayerMenu(title), plain: true);
        Layer(true);
        Page("hub", () => Lobby.ShowMultiplayerMenu(title));
        Page("host", () => Lobby.ShowHostTransportMenu(title));
        Page("Steam-mode", () => Lobby.ShowSteamHostModeMenu(title));
        Page("join-empty", () => Lobby.ShowJoinTransportMenu(title));
        Lobby._steamFriendLobbies = Friends("Ada", "Ben", "Cid", "Dee", "Eve");
        Page("join-list", () => Lobby.ShowJoinTransportMenu(title));
        Page("join-last", () => {
            Lobby.ShowJoinTransportMenu(title);
            Frame();
            ActiveItems().Single(i => i.Site == "page" && i.Key == "next").Press();
        });
        Page("LAN-host", () => Lobby.ShowConnectionMenu(title, NetRole.Host));
        Page("LAN-join", () => Lobby.ShowConnectionMenu(title, NetRole.Client));
        Prompt(true);
        Prompt(false);
        Page("error", () => Lobby.ShowConnectionErrorPopup(title, "Unavailable", "Check the connection.", () => { }), plain: true);
        Page("refusal", () => Lobby.ShowLobbyNotFoundPopup(title, Lobby.JoinFailure.NoAnswer, false, "10.0.0.17"), plain: true);
        Page("friends-hint", () => Part(typeof(Lobby), "ShowSteamFriendsHint", title), plain: true);
        foreach (bool host in new[] { true, false })
        {
            Lobby._menuTransport = Lobby.ConnectionTransport.Steam;
            Lobby._menuSelection = host ? NetRole.Host : NetRole.Client;
            Page(host ? "creating" : "joining", () => Lobby.PrepareSteamJoinConnectionUiOnly(title), plain: true);
        }
        Lobby.NetRef = Blank<NetNode>();
        foreach (bool steam in new[] { false, true })
        foreach (bool host in new[] { true, false })
        foreach (int state in new[] { 0, 1, 2 })
        {
            Lobby._role = host ? NetRole.Host : NetRole.Client;
            Lobby._menuTransport = steam ? Lobby.ConnectionTransport.Steam : Lobby.ConnectionTransport.Lan;
            Lobby._steamLobbyId = steam ? 5UL : 0;
            options.SetValue(null, state != 0);
            pairOn = linked = state == 2;
            optionsChanged = linked && !host;
            Page($"{(steam ? "Steam" : "LAN")}-{Lobby._role}-{new[] { "slots", "pair", "linked" }[state]}",
                () => { if (host) Lobby.ShowHostStatusMenu(title); else Lobby.ShowClientWaitingMenu(title); }, lobby: true);
        }
        optionsChanged = false;
        ConnectionUI.DismissAndHide();
        Frame();
    }

    // The title can move after onResize, without a second event or any change to the window dimensions.
    static void MovedLayer(Obj stage, bool host)
    {
        S.Width = 3440;
        S.Height = 1440;
        stage.x = stage.y = 0;
        if (host) { Lobby._role = NetRole.Host; Lobby.ShowHostStatusMenu(title); }
        else Lobby.ShowMultiplayerMenu(title);
        Frame();
        CoopMenuInput.Focus.Reveal();
        var selected = CoopMenuInput.Focus.Selected!;
        foreach (var x in new[] { 354, 0 })
        {
            stage.x = x;
            for (int i = 0; i < 12; i++) Frame();
            var panel = (Obj)LobbyUiNative.PanelRoot.GetValue(ui)!;
            var backdrop = Shown().OfType<Hit>().MaxBy(h => Target(h).W)!;
            int width = S.Width - 2*x;
            var now = CoopMenuInput.Focus.Selected!;
            var box = Screen(ui.root, now.W, now.H, now.X, now.Y);
            bool good = Target(backdrop).W == width && Scene(panel).OfType<Hit>().Any(h => Target(h).W == width) &&
                now.Same(selected) && Paint(Shown()).Any(p => p.Ink == Selection && p.Box.Matches(box));
            for (int i = 0; i < 12; i++) Frame();
            Check(good && Shown().Contains(backdrop) && ReferenceEquals(panel, LobbyUiNative.PanelRoot.GetValue(ui)),
                $"move {(host ? "lobby" : "hub")} x={x}, selection and stable panel");
        }
        ConnectionUI.DismissAndHide();
        Frame();
    }

    public static int RunWideMenu()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Sink()).CreateLogger();
        Lobby._log = Serilog.Log.Logger;
        Install();
        // MenuScene normally omits both parents. Restore the measured tree and keep the game layer movable.
        var stage = new dc.h2d.Layers(null);
        stage.addChild(title.root);
        title.root.addChild(ui.root);
        foreach (var name in new[] { "DrawRaisedPlate", "DrawInsetWell" })
            S.Hooks.Patch(typeof(UiChrome).GetMethod(name, All), prefix: new HarmonyMethod(typeof(MenuPadChecks), nameof(Plate)));
        S.Fields(typeof(Sprite), "color", "lib", "children");
        LobbyUiNative.CreateBody = (_, _, _, scale) => { var b = S.New<Sprite>(); b.scaleX = b.scaleY = scale; return b; };
        LobbyUiNative.ApplySkin = (_, _, _, _, _, _) => { };
        LobbyUiNative.Silhouette = _ => { };
        int cursor = 0;
        LobbyUiNative.AnimCursor = _ => ++cursor;
        Layer(true);
        // #5655 truncates half the unused width. At both 1080-high wide sizes the right bar is one pixel wider.
        foreach (var (w, h, x, y, visibleW, visibleH) in new[] {
            (1280,720,0,0,1280,720), (1280,800,0,0,1280,800), (1920,1080,0,0,1920,1080),
            (1920,1200,0,0,1920,1200), (2560,1440,0,0,2560,1440), (3840,2160,0,0,3840,2160),
            (1280,1024,0,112,1280,800), (2560,1080,255,0,2049,1080),
            (3440,1440,354,0,2732,1440), (3840,1080,895,0,2049,1080) })
        {
            (S.Width, S.Height, stage.x, stage.y) = (w, h, x, y);
            clip = new Rect(x, y, visibleW, visibleH);
            int before = failures, start = checks;
            clicks = marks = 0;
            DrawPages();
            Console.WriteLine($"ROW {w}x{h} checks={checks-start} failed={failures-before} click={clicks} focus={marks}");
        }
        MovedLayer(stage, false);
        MovedLayer(stage, true);
        Console.WriteLine($"WideMenu checks={checks} failed={failures}");
        return failures;
    }
}
