// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
// The co-op pages with a gamepad and with the keyboard. The DLL builds every page (LobbySession.Show*, the hidden
// ConnectionUI panel and the lobby layer on top). The fixture presses buttons, reads the drawn selection off the scene and
// records what the button closures call. It uses no type that the base build lacks, so the base build runs the same rows.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.Tools;
using HarmonyLib;
using HaxeProxy.Runtime;
using Lobby = DeadCellsMultiplayerMod.LobbySession;
using Obj = dc.h2d.Object;
using S = MenuScene;

public static partial class MenuPadChecks
{
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const int Selection = 0x59D5FF, SelectionOff = 0x3B7F9B;
    static readonly List<string> calls = new();
    static int checks, failures;
    static bool russian, pad = true, layer, allReady, pairOn, linked, optionsChanged;
    static ulong joined;
    static string? language;    // LobbyPageTexts.cs
    static bool realOffer;
    static TitleScreen title = null!;
    static ConnectionUI ui = null!;
    static Action afterFrame = null!, watch = null!;

    static void Check(bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
    }
    static T Blank<T>() where T : class => S.Blank<T>();
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool Ready(ref bool __result) { __result = allReady; return false; }
    static bool Compatible(out string __0, ref bool __result) { __0 = "OK"; return Yes(ref __result); }
    static bool Did(MethodBase __originalMethod) { calls.Add(__originalMethod.Name); return false; }
    static bool DidTrue(MethodBase __originalMethod, ref bool __result) { calls.Add(__originalMethod.Name); return Yes(ref __result); }
    static void Opened(MethodBase __originalMethod) => calls.Add(__originalMethod.Name);
    static bool Continue(ref string __result) { __result = "Continue (Normal Mode)"; return false; }
    static bool Slot(ref int __result) { __result = 0; return false; }
    static bool Language(ref string __result) { __result = language ?? (russian ? "ru" : "en"); return false; }
    static bool Russian(ref bool __result) { __result = russian; return false; }
    static bool NoSlots(ref List<_ConnectionUI.LobbyPlayerSlot> __result) { __result = new(); return false; }
    static bool Signature(ref string __result) { __result = ""; return false; }
    static bool Ring(dc.h2d.Graphics __0, double __1, double __2, double __3, double __4) { S.Put(__0, "ring", (__1, __2, __3, __4)); return false; }
    static bool Disc(dc.h2d.Graphics __0, double __1, double __2, double __3, int __4)
    {
        if (S.Peek(__0, "discs") is not List<(double, double, double, int)> list) S.Put(__0, "discs", list = new());
        list.Add((__1, __2, __3, __4));
        return false;
    }
    static void Wiped(Obj __instance) => S.Put(__instance, "discs", null);
    static bool Players()
    {
        LobbyModel.Players.Clear();
        LobbyModel.Players.Add(new LobbyPlayer { Id = 1, Name = "Ann", IsHost = true, IsYou = Lobby._inHostStatusMenu, Ready = Lobby._localReady });
        LobbyModel.Players.Add(new LobbyPlayer { Id = 2, Name = "Bob", IsYou = !Lobby._inHostStatusMenu });
        LobbyModel.LocalId = Lobby._inHostStatusMenu ? 1 : 2;
        return false;
    }
    static bool PairOn(ref bool __result) { __result = pairOn; return false; }
    static bool PairLink(ref bool __result) { __result = linked; return false; }
    static bool partnerPlays, outside;
    static bool Outside(ref bool __result) { __result = outside; return false; }
    static bool? continuesSlot;
    static bool ContinuesSlot(ref bool? __result) { __result = continuesSlot; return false; }
    static bool PartnerPlays(ref bool __result) { __result = partnerPlays; return false; }
    static bool Role(ref NetRole __result) { __result = Lobby._role; return false; }
    static TwinCells.Pairs.PairView? pairView;
    static bool Panel(ref TwinCells.Pairs.PairView __result) { __result = pairView ?? new(TwinCells.Pairs.PairCopy.Ready, "partner"); return false; }
    const string Changed = "The host changed the run options. Press Ready again.";
    static bool Revision(ref int __result)
    {
        if (realOffer) return true;
        if (optionsChanged) ConnectionUI.AddPendingInfo(Changed, 0xFFD080, false, true);
        __result = 1;
        return false;
    }
    static bool Join(MethodBase __originalMethod, ulong __0) { joined = __0; return Did(__originalMethod); }

    // The patch methods of part 10 carry a counter parameter of the build, so they are called instead of installed.
    static object?[] Part(Type type, string name, params object?[] args)
    {
        var method = type.GetMethod(name, All)!;
        var all = method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray();
        try { method.Invoke(null, all); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
        return all;
    }
    static readonly Dictionary<string, string> PagePatches = new()
    {
        ["ShowMultiplayerMenu"] = "AfterHub", ["ShowHostTransportMenu"] = "AfterHostTransport", ["ShowSteamHostModeMenu"] = "AfterSteamHostMode",
        ["ShowJoinTransportMenu"] = "AfterJoinTransport", ["ShowConnectionMenu"] = "AfterLanSetup"
    };
    static void BeforePage(out IntPtr __state) => __state = (IntPtr)Part(typeof(LobbyUiPages), "BeforeShow", IntPtr.Zero)[0]!;
    static void AfterPage(MethodBase __originalMethod, IntPtr __state) => Part(typeof(LobbyUiPages), PagePatches[__originalMethod.Name], __state);
    static void AfterLobby() => Part(typeof(LobbyUi), "AfterShow");

    static void Patch(Type type, string name, string prefix) =>
        S.Prefix(type.GetMethods(All | BindingFlags.DeclaredOnly).First(m => m.Name == name), prefix, typeof(MenuPadChecks));

    static void Install()
    {
        S.Install();
        // game
        S.Methods(typeof(TitleScreen), nameof(MenuScene.Skip), "clearMenu");
        S.Prefix(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.Connection.LightingInitializer.MainPageLightingInitializer).GetConstructors()[0], nameof(Skip), typeof(MenuPadChecks));
        Patch(typeof(ModCore.Events.EventSystem), "AddReceiver", nameof(Skip));
        Patch(typeof(LobbyText), "get_Lang", nameof(Language));
        Patch(typeof(TwinCells.UI.GameLanguage), "IsRussian", nameof(Russian));
        // drawing without a proxy in between
        foreach (var name in new[] { "FillRoundRect", "DrawSoftShadow", "DrawRaisedPlate", "DrawInsetWell", "DrawContentCard" })
            Patch(typeof(UiChrome), name, nameof(Skip));
        Patch(typeof(UiChrome), "DrawHoverRing", nameof(Ring));
        foreach (var name in new[] { "DrawStyledPanelFrame", "PlaceLobbyBeheadedUnderPlayerList", "ClearLobbyBeheadedSprites", "HideLobbyBeheadedSprites",
            "TickLobbyHeadBones", "FlushPendingLobbyBeheadedSkinApply", "PushLobbyBeheadedLighting", "SetHxdTextInput", "EnsurePromptWindowHook", "RemovePromptWindowHook" })
            Patch(typeof(ConnectionUI), name, nameof(Skip));
        Patch(typeof(LobbyHeadFx), "TickAll", nameof(Skip));
        Patch(typeof(_ConnectionUI), "GetLobbyPlayerSlots", nameof(NoSlots));
        Patch(typeof(_ConnectionUI), "BuildLobbySlotsSignature", nameof(Signature));
        foreach (var type in new[] { typeof(LobbyUiView), typeof(LobbyUiPageView) }) Patch(type, "Fill", nameof(Skip));
        Patch(typeof(LobbyUiView), "Circle", nameof(Disc));
        S.Hooks.Patch(typeof(dc.h2d.Graphics).GetMethod("clear"), postfix: new HarmonyMethod(typeof(MenuPadChecks), nameof(Wiped)));
        // session boundary
        foreach (var name in new[] { "RemoveMenuItems", "SetIsMainMenu", "GetIsMainMenu", "PublishLobbyDifficulty", "SaveConfig", "RequestSteamFriendLobbyRefresh", "SendUsernameToRemote" })
            Patch(typeof(Lobby), name, nameof(Skip));
        Patch(typeof(Lobby), "HandleSteamFriendLobbyJoinRequest", nameof(Join));
        foreach (var name in new[] { "ReturnFromMultiplayerHubToTitle", "StartSteamHost", "StartSteamJoin", "OpenSteamFriendsJoinOverlay",
            "OpenSteamHostInviteOverlay", "StopNetworkFromMenu", "DisconnectFromMenu", "ToggleLocalReadyFromMenu", "OpenMultiplayerSlotMenu", "StartHostRunNormalMode",
            "OpenHostCustomMode", "ContinueHostRun", "CycleLobbyDifficulty", "StartHostServerOnly", "SelectPair" })
            Patch(typeof(Lobby), name, nameof(Did));
        Patch(typeof(Lobby), "StartNetwork", nameof(DidTrue));
        foreach (var name in new[] { "ShowMultiplayerMenu", "ShowHostTransportMenu", "ShowSteamHostModeMenu", "ShowJoinTransportMenu", "ShowConnectionMenu", "ShowHostStatusMenu", "ShowClientWaitingMenu" })
            S.Hooks.Patch(typeof(Lobby).GetMethod(name, All), postfix: new HarmonyMethod(typeof(MenuPadChecks), nameof(Opened)) { priority = Priority.First });
        Patch(typeof(Lobby), "AllPlayersReady", nameof(Ready));
        Patch(typeof(Lobby), "CanChangeDifficulty", nameof(Yes));
        Patch(typeof(Lobby), "GetContinueButtonLabel", nameof(Continue));
        S.Prefix(typeof(Lobby).GetMethods(All).Single(m => m.Name == "IsHostContinueCompatible"), nameof(Compatible), typeof(MenuPadChecks));
        Patch(typeof(Lobby), "ResolveSaveSlotNumber", nameof(Slot));
        Patch(typeof(Lobby), "DrawClientDifficulty", nameof(Revision));
        Patch(typeof(TwinCells.Pairs.PairMode), "get_Enabled", nameof(PairOn));
        Patch(typeof(NetNode), "get_PairLinked", nameof(PairLink));
        if (typeof(NetNode).GetProperty("PartnerInWorld", All) != null) Patch(typeof(NetNode), "get_PartnerInWorld", nameof(PartnerPlays));
        Patch(typeof(Lobby), "get_CurrentRole", nameof(Role));
        Patch(typeof(NetNode), "get_PairPanel", nameof(Panel));
        Patch(typeof(MultiplayerUI), "PushSystemMessage", nameof(Skip));
        typeof(Lobby).GetField("_hostDifficultyLoaded", All)!.SetValue(null, true);
        if (typeof(ConnectionUI).Assembly.GetType("TwinCells.UI.CoopMenuInput") is { } input)
        {
            S.Hooks.Patch(input.GetMethod("Release", All), transpiler: new HarmonyMethod(typeof(MenuScene), nameof(MenuScene.Redirect)));
            watch = input.GetMethod("Watch", All)!.CreateDelegate<Action>();
        }
        else watch = () => { };
        foreach (var name in new[] { "RebuildTextPromptUi", "RefreshPromptValueText" })
            S.Hooks.Patch(typeof(ConnectionUI).GetMethod(name, All), transpiler: new HarmonyMethod(typeof(MenuScene), nameof(MenuScene.Redirect)));

        // the lobby layer, as LobbyUi.Install patches it
        LobbyUiNative.Bind();
        LobbyUiPages.Bind();
        LobbyUiNative.CreateBody = (_, _, _, _) => null!;
        LobbyUiNative.CreateHead = (_, _) => null!;
        LobbyUiNative.TextWidth = t => (int)((S.Peek(t, "text") as string ?? "").Length * 7);
        LobbyUiNative.TextHeight = _ => 16;
        LobbyUiNative.RoundRect = (g, _, _, w, h, _, color, _) => S.Drawn(g).Add((color, w, h));
        LobbyUiNative.LobbyCode = () => Lobby._menuTransport == Lobby.ConnectionTransport.Steam ? "abc123" : "";
        LobbyUiNative.CopyCode = () => { calls.Add("copied"); return true; };
        LobbyUiNative.Toast = (_, _, _) => { };
        Patch(typeof(LobbyModel), "Poll", nameof(Players));
        Patch(typeof(LobbyColorState), "get_CanPick", nameof(Yes));
        LobbyColorState.RequestHandler = i => calls.Add("colour " + i);
        foreach (var show in PagePatches.Keys)
            S.Hooks.Patch(typeof(Lobby).GetMethod(show, All), new HarmonyMethod(typeof(MenuPadChecks), nameof(BeforePage)) { priority = Priority.First },
                new HarmonyMethod(typeof(MenuPadChecks), nameof(AfterPage)) { priority = Priority.Last });
        foreach (var show in new[] { "ShowHostStatusMenu", "ShowClientWaitingMenu" })
            S.Hooks.Patch(typeof(Lobby).GetMethod(show, All), postfix: new HarmonyMethod(typeof(MenuPadChecks), nameof(AfterLobby)));
        afterFrame = () => Part(typeof(LobbyUi), "AfterFrame");

        title = S.New<TitleScreen>();
        S.Put(title, "root", new dc.h2d.Layers(null));
        S.Put(title, "destroyed", false);
        Lobby.StoreTitleScreen(title);
        ui = new ConnectionUI(title);
        S.Put(ui, "destroyed", false);
        S.Put(ui, "tmod", 1.0);
    }

    static void Layer(bool on)
    {
        ConnectionUI.DismissAndHide();
        Frame();
        layer = on;
        typeof(LobbyUi).GetField("_on", All)!.SetValue(null, on);
        if (on) LobbyUiPages.Enable(); else LobbyUiPages.Disable();
    }

    // ---- one frame, one press ----
    static void Frame()
    {
        ui.update();
        watch();
        if (layer) afterFrame();
        S.KeyPresses.Clear();
        S.PadPresses.Clear();
    }
    static int Code(string name) => name switch
    {
        "up" => pad ? 12 : 38, "left" => pad ? 14 : 37, "down" => pad ? 13 : 40, "right" => pad ? 15 : 39,
        "confirm" => pad ? 0 : 13, _ => pad ? 1 : 27
    };
    static void Hold(string name)
    {
        (pad ? S.Pads : S.Keys).Add(Code(name));
        (pad ? S.PadPresses : S.KeyPresses).Add(Code(name));
        Frame();
    }
    static void Lift(string name) { (pad ? S.Pads : S.Keys).Remove(Code(name)); Frame(); }
    static void Tap(params string[] names) { foreach (var name in names) { Hold(name); Lift(name); } }

    // ---- what the player sees ----
    static IEnumerable<Obj> Scene(Obj top) => S.Kids(top).SelectMany(x => Scene(x).Prepend(x));
    static List<Obj> Shown() => Scene((Obj)S.Peek(ui, "root")!).Where(S.Visible).ToList();
    static string TextIn(List<Obj> scene, double x, double y, double w, double h) => string.Join(" | ", scene.OfType<dc.ui.Text>()
        .Where(t => S.Number(t, "x") >= x - 1 && S.Number(t, "x") <= x + w && S.Number(t, "y") >= y - 1 && S.Number(t, "y") <= y + h)
        .OrderBy(t => S.Number(t, "y") > y + h / 2).ThenBy(t => S.Number(t, "x")).Select(t => (string)S.Peek(t, "text")!).Where(t => t.Length > 0));
    static double Scale => Math.Min(S.Width / 640.0, S.Height / 384.0);

    /// <summary>Every button of the page and whether it is drawn selected. Works on the pixels, not on the selection code.</summary>
    static List<(string Text, bool Lit, double X, double Y)> Buttons()
    {
        var scene = Shown();
        var found = new List<(string, bool, double, double)>();
        foreach (var g in scene.OfType<dc.h2d.Graphics>())
        {
            var drawn = S.Drawn(g);
            // A button is a frame: an edge and a face inside. The two player cards are taller.
            if (drawn.Count >= 2 && drawn[1].W < drawn[0].W && drawn[0].H < 105 * Scale)
            {
                var (color, w, h) = drawn[0];
                double x = S.Number(g, "x"), y = S.Number(g, "y");
                var text = TextIn(scene, x, y, w, h);
                found.Add((text.Length > 0 ? text : x < S.Width / 2 ? "page <" : "page >", color is Selection or SelectionOff, x, y));
            }
            if (S.Peek(g, "discs") is List<(double X, double Y, double R, int Color)> discs)
                foreach (var disc in discs.Where(d => d.R > 7 * Scale && d.R < 9.5 * Scale).GroupBy(d => (int)d.X).Select(d => d.First()))
                    found.Add(("colour " + (int)disc.X, scene.OfType<dc.h2d.Graphics>().Any(o => o != g && S.Peek(o, "discs") is List<(double X, double Y, double R, int Color)> marks &&
                        marks.Any(m => m.Color == Selection && (int)m.X == (int)disc.X)), disc.X, disc.Y));
        }
        // The panel without the lobby layer: a button is what takes a click, the selection is the ring. A disabled button
        // takes no click, so it only shows up while it is selected.
        if (found.Count == 0)
        {
            foreach (var hit in scene.OfType<dc.h2d.Interactive>().Where(i => S.Number(i, "w") < S.Width * 0.9))
            {
                double x = S.Number(hit, "x"), y = S.Number(hit, "y"), w = Convert.ToDouble(S.Peek(hit, "w")), h = Convert.ToDouble(S.Peek(hit, "h"));
                found.Add((TextIn(scene, x, y, w, h), scene.OfType<dc.h2d.Graphics>().Any(g => S.Peek(g, "ring") is (double rx, double ry, double, double) && rx == x && ry == y), x, y));
            }
            foreach (var ring in scene.OfType<dc.h2d.Graphics>().Select(g => S.Peek(g, "ring")).OfType<(double X, double Y, double W, double H)>())
                if (found.All(b => b.Item3 != ring.X || b.Item4 != ring.Y)) found.Add((TextIn(scene, ring.X, ring.Y, ring.W, ring.H), true, ring.X, ring.Y));
        }
        return found;
    }
    static string Lit()
    {
        var lit = Buttons().Where(b => b.Lit).Select(b => b.Text).ToArray();
        return lit.Length == 0 ? "" : string.Join(" + ", lit);
    }
    static bool On(string text) => Lit().StartsWith(text, StringComparison.Ordinal);
    // The line under the last button row. The pair panel has its status lines below it.
    static string Hint()
    {
        double bar = Buttons().Max(b => b.Y) + 26 * Scale * 0.8;
        return Shown().OfType<dc.ui.Text>().Where(t => S.Number(t, "y") > bar).OrderBy(t => S.Number(t, "y")).Select(t => (string)S.Peek(t, "text")!).FirstOrDefault() ?? "";
    }
    static string Took() { var all = string.Join(",", calls); calls.Clear(); return all; }

    // Steers by the drawn positions, as a player does.
    static bool Go(string text)
    {
        if (Lit().Length == 0) Tap("down");
        var seen = new HashSet<string>();
        for (int step = 0; step < 40 && !On(text); step++)
        {
            var all = Buttons();
            if (all.All(b => !b.Lit) || all.All(b => !b.Text.StartsWith(text, StringComparison.Ordinal))) return false;
            var from = all.First(b => b.Lit);
            var to = all.First(b => b.Text.StartsWith(text, StringComparison.Ordinal));
            var way = Math.Abs(to.Y - from.Y) > 8 ? to.Y > from.Y ? "down" : "up" : to.X > from.X ? "right" : "left";
            if (!seen.Add($"{from.X},{from.Y} {way}")) way = way is "down" or "up" ? to.X > from.X ? "right" : "left" : to.Y > from.Y ? "down" : "up";
            Tap(way);
        }
        return On(text);
    }

    /// <summary>Selects every button of the page with the four directions alone.</summary>
    static void Reach(string page, int least)
    {
        var rng = new Random(7);
        var want = Buttons().Select(b => b.Text).ToHashSet();
        var got = new HashSet<string>();
        bool one = true;
        for (int i = 0; i < 1500 && (layer ? !got.SetEquals(want) : got.Count < least); i++)
        {
            Tap(new[] { "up", "down", "left", "right" }[rng.Next(4)]);
            got.Add(Lit());
            one &= Buttons().Count(b => b.Lit) == 1;
        }
        var missing = want.Except(got).ToArray();
        want.UnionWith(got);
        Check(want.Count >= least && missing.Length == 0 && one, $"{page}: every button can be selected ({want.Count}), one at a time" +
            (missing.Length > 0 ? $"; not reached: {string.Join(" / ", missing)}" : ""));
    }

    // A page that a press did not open takes confirm and Cancel after a moment.
    static void Open(Action show, bool fresh = true) { calls.Clear(); show(); Frame(); if (fresh) Thread.Sleep(380); calls.Clear(); }
    static string Device => (layer ? "" : "plain panel, ") + (pad ? "gamepad" : "keyboard");

    static void Pages()
    {
        Lobby._steamFriendLobbies = new();
        // Closed first, so each device starts like a player: from the title screen.
        void Fresh() { ConnectionUI.DismissAndHide(); Frame(); S.Exclusive.Clear(); S.Put(S.Controller, "exclusiveId", null); }
        Fresh();
        Open(() => Lobby.ShowMultiplayerMenu(title));
        Reach($"Hub, {Device}", 3);
        Check(Go("Host game") && Press() == "ShowHostTransportMenu", $"Hub, {Device}: Host game opens the host page");
        Reach($"Host page, {Device}", 3);
        Tap("cancel");
        Check(Took() == "ShowMultiplayerMenu" && On("Host game"), $"Host page, {Device}: Cancel goes back, and the hub still has Host game selected ({Lit()})");
        Check(Go("Join game") && Press() == "ShowJoinTransportMenu", $"Hub, {Device}: Join game opens the join page");
        Reach($"Join page without friends, {Device}", 4);
        Check(Go(layer ? "Steam friends" : "Open Steam friends") && Press() == "OpenSteamFriendsJoinOverlay", $"Join page, {Device}: Steam friends opens the overlay");
        Check(Go(layer ? "Lobby code" : "Join by Steam") && Press() == "StartSteamJoin", $"Join page, {Device}: the lobby code is joined");
        Open(() => Lobby.ShowSteamHostModeMenu(title));
        Check(Go(layer ? "Friends only" : "Steam friends-only") && Press() == "StartSteamHost", $"Steam host page, {Device}: Friends only starts the lobby");
        Tap("cancel");
        Check(Took() == "ShowHostTransportMenu", $"Steam host page, {Device}: Cancel goes back");
        Open(() => Lobby.ShowMultiplayerMenu(title));
        Tap("cancel");
        Check(Took() == "ReturnFromMultiplayerHubToTitle", $"Hub, {Device}: Cancel leaves to the title");
    }
    static string Press() { calls.Clear(); Tap("confirm"); return Took(); }

    static List<SteamConnect.FriendLobbyInfo> Friends(params string[] names) =>
        names.Select((n, i) => new SteamConnect.FriendLobbyInfo { PersonaName = n, LobbyId = (ulong)(100 + n[0]), HostSteamId = 5 }).ToList();

    static void FriendList()
    {
        Lobby._steamFriendLobbies = Friends("Ada", "Ben", "Cid", "Dee", "Eve");
        Open(() => Lobby.ShowJoinTransportMenu(title));
        Reach($"Join page with friends, {Device}", 9);
        Open(() => Lobby.ShowMultiplayerMenu(title));      // back on the first page of the list
        Open(() => Lobby.ShowJoinTransportMenu(title));
        Check(Go("Cid"), $"Join page, {Device}: a friend can be selected");
        // The list refreshes by itself while the page is open. A new friend is added above the selected one.
        Lobby._steamFriendLobbies = Friends("Abe", "Ada", "Ben", "Cid", "Dee", "Eve");
        Open(() => Lobby.ShowJoinTransportMenu(title), fresh: false);
        Check(On("Cid"), $"Join page, {Device}: the selection follows the friend through a list refresh ({Lit()})");
        Check(Press() == "HandleSteamFriendLobbyJoinRequest", $"Join page, {Device}: confirm joins the friend");
        Check(Go("page >") && Press() == "" && Buttons().Any(b => b.Text.StartsWith("Eve")) && On("page >"),
            $"Join page, {Device}: the second page of friends, and the arrow stays selected ({Lit()})");
        Lobby._steamFriendLobbies = new();
        Open(() => Lobby.ShowJoinTransportMenu(title));
        Check(Lit().Length > 0 && Buttons().Count(b => b.Lit) == 1, $"Join page, {Device}: something is still selected when the last friend leaves ({Lit()})");
        Namesakes();
    }

    // Steam names are not unique, and a name that Steam has not loaded yet is "Steam friend" for everybody.
    static void Namesakes()
    {
        static SteamConnect.FriendLobbyInfo Friend(string name, ulong lobby) => new() { PersonaName = name, LobbyId = lobby, HostSteamId = 5 };
        Open(() => Lobby.ShowMultiplayerMenu(title));
        Lobby._steamFriendLobbies = new() { Friend("Sam", 901), Friend("Sam", 902), Friend("", 903), Friend("", 904) };
        Open(() => Lobby.ShowJoinTransportMenu(title));
        Go(layer ? "LAN" : "Lan join");      // from above, so that the first Sam is reached first
        Go("Sam");
        var lit = new List<int>();
        var rows = new List<double>();
        for (int i = 0; i < 4; i++)
        {
            lit.Add(Buttons().Count(b => b.Lit));
            rows.Add(Buttons().First(b => b.Lit).Y);
            if (i < 3) Tap("down");
        }
        Check(lit.All(n => n == 1) && rows.Distinct().Count() == 4, $"Join page, {Device}: friends with one name are four entries, one selected at a time ({string.Join(",", lit)})");
        Tap("up", "up");
        Press();
        Check(joined == 902, $"Join page, {Device}: confirm joins the second of two friends with one name (lobby {joined})");
        Lobby._steamFriendLobbies = new() { Friend("Abe", 900), Friend("Sam", 901), Friend("Sam", 902), Friend("", 903) };
        Open(() => Lobby.ShowJoinTransportMenu(title), fresh: false);
        Press();
        Check(joined == 902, $"Join page, {Device}: and still does after the list was refreshed (lobby {joined})");
        Tap("down");
        Lobby._steamFriendLobbies = new() { Friend("Abe", 900), Friend("Max", 903), Friend("Sam", 901), Friend("Sam", 902) };
        Open(() => Lobby.ShowJoinTransportMenu(title), fresh: false);
        Press();
        Check(joined == 903, $"Join page, {Device}: the selection follows a friend whose name has just been loaded (lobby {joined})");
        Lobby._steamFriendLobbies = new();
    }

    static void Lan()
    {
        Lobby._mpIp = "10.0.0.17";
        Lobby._mpPort = 1234;
        Lobby._username = "ann";
        Open(() => Lobby.ShowConnectionMenu(title, NetRole.Client));
        Reach($"LAN page, {Device}", 5);
        Check(Go("10.0.0.17"), $"LAN page, {Device}: the address can be selected");
        Hold("confirm");
        Check(ConnectionUI.IsTextPromptOpen(), $"LAN page, {Device}: confirm opens the text prompt");
        Lift("confirm");
        Check(ConnectionUI.IsTextPromptOpen(), $"LAN page, {Device}: the prompt stays open when the button is released");
        if (pad)
        {
            // last digit 7: select it, two up, then one more place with a 0
            Tap("up", "up", "up", "right", "up");
            Check(Shown().OfType<dc.ui.Text>().Any(t => ((string)S.Peek(t, "text")!).StartsWith("Up and down")), "LAN page, gamepad: the prompt explains the gamepad keys");
            Tap("confirm");
            Check(Lobby._mpIp == "10.0.0.190", $"LAN page, gamepad: the address is edited digit by digit ({Lobby._mpIp})");
            Tap("confirm", "left", "down");
            Tap("confirm");
            Check(Lobby._mpIp == "10.0.0.19", $"LAN page, gamepad: a blank deletes the digit ({Lobby._mpIp})");
            Go("ann");
            Tap("confirm", "up", "up", "up", "confirm");
            Check(Lobby._username == "anp", $"LAN page, gamepad: the name is edited letter by letter ({Lobby._username})");
            Go("10.0.0.19");
        }
        else
        {
            // The window event closes the prompt before the page reads the same Enter.
            S.Keys.Add(13);
            S.KeyPresses.Add(13);
            typeof(ConnectionUI).GetMethod("CloseTextPrompt", All)!.Invoke(ui, new object[] { true });
            Frame();
            Lift("confirm");
        }
        Check(!ConnectionUI.IsTextPromptOpen() && On("10.0.0.1"), $"LAN page, {Device}: the prompt closes once and the address stays selected ({Lit()})");
        Tap("cancel");
        Check(calls.LastOrDefault() == "ShowJoinTransportMenu", $"LAN page, {Device}: Cancel goes back ({Took()})");
        Took();
    }

    static void LobbyPages()
    {
        Lobby._menuTransport = Lobby.ConnectionTransport.Steam;
        Lobby._steamLobbyId = 5;
        Lobby._localReady = false;
        Open(() => Lobby.ShowHostStatusMenu(title));
        if (Lit() == "") Tap("down");
        Check(On("Ready"), $"Host lobby, {Device}: Ready is selected first ({Lit()})");
        Reach($"Host lobby, {Device}", layer ? 16 : 10);
        Check(Go(layer ? "Slot 1" : "Save: Slot 1") && Hint().Length > 0, $"Host lobby, {Device}: the save slot can be selected");
        for (int i = 0; i < 3; i++) Lobby.ShowHostStatusMenu(title);
        Lobby._localReady = true;
        Lobby.ShowHostStatusMenu(title);
        Frame();
        Check(On(layer ? "Slot 1" : "Save: Slot 1"), $"Host lobby, {Device}: the selection survives the refresh once a second ({Lit()})");
        Check(Press() == "OpenMultiplayerSlotMenu", $"Host lobby, {Device}: confirm opens the save slots");
        if (layer)
        {
            Check(Go("Lobby code") && Press() == "copied", $"Host lobby, {Device}: the lobby code is copied");
            var colour = Buttons().Where(b => b.Text.StartsWith("colour")).OrderBy(b => b.X).ElementAt(4).Text;
            Check(Go(colour) && Press() == "colour 4", $"Host lobby, {Device}: a colour is chosen");
        }
        // A press meant for the request page must not start anything in the lobby that opens over it.
        Lobby._menuSelection = NetRole.Host;
        allReady = true;
        Open(() => Lobby.PrepareSteamJoinConnectionUiOnly(title));
        if (Lit() == "") Tap("down");
        Check(On("Back"), $"Request page, {Device}: Back is selected while the lobby is created ({Lit()})");
        Lobby.ShowHostStatusMenu(title);
        calls.Clear();
        Tap("confirm");
        Check(Took() == "" && On("Ready"), $"Request page, {Device}: the lobby opens over it with Ready selected and takes no stray press ({Lit()})");
        allReady = false;
        Thread.Sleep(400);
        Tap("cancel");
        Check(Took() == "" && On("Back"), $"Host lobby, {Device}: a short Cancel only selects the exit ({Lit()})");
        Check(!layer || Hint().Contains("hold Cancel"), $"Host lobby, {Device}: the hint says how to leave ({Hint()})");
        Hold("cancel");
        for (int i = 0; i < 5; i++) { Thread.Sleep(200); Frame(); }
        var left = Took();
        Check(left == "StopNetworkFromMenu,ShowHostTransportMenu", $"Host lobby, {Device}: Cancel held leaves once ({left})");
        Lift("cancel");

        Lobby._menuTransport = Lobby.ConnectionTransport.Lan;
        Open(() => Lobby.ShowClientWaitingMenu(title));
        if (Lit() == "") Tap("down");
        Check(On("Ready") && Press() == "ToggleLocalReadyFromMenu", $"Guest lobby, {Device}: Ready is selected first and pressed");
        Reach($"Guest lobby, {Device}", layer ? 10 : 5);
    }

    static void Notices()
    {
        Took();
        bool closed = false;
        Open(() => Lobby.ShowConnectionErrorPopup(title, "Connection failed.", "Check the connection.", () => closed = true));
        if (Lit() == "") Tap("down");
        Check(On("OK"), $"Notice, {Device}: OK is selected ({Lit()})");
        Tap("confirm");
        Check(closed, $"Notice, {Device}: confirm closes it");
        closed = false;
        Open(() => Lobby.ShowConnectionErrorPopup(title, "Connection failed.", "Check the connection.", () => closed = true));
        Tap("cancel");
        Check(closed, $"Notice, {Device}: Cancel closes it too");
    }

    static void Controls()
    {
        ConnectionUI.DismissAndHide();
        Frame();
        Check(S.TitleHasControls, $"Title, {Device}: has its controls while no page is open");
        // The page opens on the press of the title menu's own item.
        S.Pads.Add(0);
        S.PadPresses.Add(0);
        calls.Clear();
        Lobby.ShowMultiplayerMenu(title);
        Frame();
        Check(Took() == "ShowMultiplayerMenu" && Lit().Length > 0, $"Hub, {Device}: the press that opened it selects and presses nothing more ({Lit()})");
        Check(!S.TitleHasControls, $"Hub, {Device}: the title menu under it no longer reads the buttons");
        S.Pads.Clear();
        Frame();
        S.Put(S.Controller, "suspendTimer", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + 60);
        var before = Lit();
        Tap("right");
        Check(Lit() == before, $"Hub, {Device}: suspended controls move nothing");
        S.Put(S.Controller, "suspendTimer", 0.0);
        // A native window over the page (the save chooser, a question box) has the controls until it closes.
        var other = NativeWindow();
        Tap("right", "confirm");
        Check(Lit() == before && Took() == "", $"Hub, {Device}: a native window over the page keeps its buttons");
        S.Dispose(other);
        Tap("right");
        Check(Lit() != before, $"Hub, {Device}: and gives them back");
        title.ShouldAutoHideConnectionUI(false);
        Frame();
        Check(S.TitleHasControls, $"Hub, {Device}: hidden pages release the controls");
        title.ShouldAutoHideConnectionUI(true);
        Frame();
        // The run starts: the title process goes away without another update of its children.
        S.Put(ui, "destroyed", true);
        watch();
        Check(S.TitleHasControls, $"Run start, {Device}: the hero gets the controls even without a last update");
        S.Put(ui, "destroyed", false);
        typeof(ConnectionUI).GetField("Instance", All)!.SetValue(null, ui);
        // The save chooser or Options is open while a connection fails or an invite is accepted. The new page is under it.
        foreach (var (name, button, opens, show) in new (string, string, string, Action)[]
        {
            ("connection failed", "OK", "ShowConnectionMenu", () => Lobby.ShowLobbyNotFoundPopup(title, Lobby.JoinFailure.NoAnswer, false, null)),
            ("invite accepted", "Back", "ShowJoinTransportMenu", () => Lobby.PrepareSteamJoinConnectionUiOnly(title))
        })
        {
            Lobby._menuTransport = Lobby.ConnectionTransport.Steam;
            Lobby._menuSelection = NetRole.Client;
            ConnectionUI.DismissAndHide();
            Frame();
            var window = NativeWindow();
            calls.Clear();
            show();
            Frame();
            Tap("down", "confirm", "cancel");
            var did = Took();
            Check(did == "" && ReferenceEquals(S.Peek(S.Controller, "exclusiveId"), S.Peek(window, "id")),
                $"{name}, {Device}: a window that was open before the page keeps the controls ({did})");
            S.Pads.Add(1);      // the press that closes the window
            S.PadPresses.Add(1);
            S.Dispose(window);
            Frame();
            did = Took();
            S.Pads.Clear();
            Frame();
            Check(did == "" && !S.TitleHasControls, $"{name}, {Device}: the page has them once the window is closed, and takes no press of it ({did})");
            Thread.Sleep(380);
            Tap("down");
            bool on = On(button);
            did = Press();
            Check(on && did == opens, $"{name}, {Device}: then its button works ({on}|{did})");
        }
        UnderChooser();
    }

    // The join fails while the save chooser is open. Closing the chooser draws the join page, and the reason has to survive that.
    static void UnderChooser()
    {
        var kind = typeof(Lobby).GetField("_multiplayerSaveMenuKind", All)!;
        Lobby._menuTransport = Lobby.ConnectionTransport.Lan;
        Lobby._menuSelection = NetRole.Client;
        ConnectionUI.DismissAndHide();
        Frame();
        kind.SetValue(null, Enum.Parse(kind.FieldType, "MultiplayerSlots"));
        typeof(Lobby).GetField("_multiplayerSaveMenuReturnRole", All)!.SetValue(null, NetRole.Client);
        var window = NativeWindow();
        Lobby.NotifyClientConnectFailed(Lobby.JoinFailure.NoAnswer);
        Pump();
        S.Dispose(window);
        typeof(Lobby).GetMethod("Hook_TitleScreen_onLeavingSaveMenu", All)!.Invoke(null, new object[] { (Hook_TitleScreen.orig_onLeavingSaveMenu)(_ => { }), title });
        Frame();
        Pump();
        Thread.Sleep(380);
        Tap("down");
        bool on = On("OK");
        string text = TextIn(Shown(), 0, 0, S.Width, S.Height);
        calls.Clear();
        var did = Press();
        Check(on && text.Contains("The host did not answer") && did == "ShowConnectionMenu", $"join failed under the save chooser, {Device}: the reason is there after it, and OK works ({on}|{did})");
        kind.SetValue(null, Enum.Parse(kind.FieldType, "None"));
    }
    static void Pump()
    {
        for (int i = 0; i < 3; i++)
        {
            MainThreadPump.ProcessMainThreadQueue();
            var notice = typeof(Lobby).GetField("_pendingRefusal", All)!.GetValue(null);
            notice?.GetType().GetField("RetryAt", All)!.SetValue(notice, 0L);
            Lobby.UpdateHostDisconnectCountdown();
        }
        MainThreadPump.ProcessMainThreadQueue();
        Frame();
    }
    static dc.tool.ControllerAccess NativeWindow()
    {
        var window = S.New<dc.tool.ControllerAccess>();
        var id = S.New<dc.String>();
        S.Put(window, "id", id);
        S.Exclusive.Add(window);
        S.Put(S.Controller, "exclusiveId", id);
        return window;
    }

    static void Mouse()
    {
        Open(() => Lobby.ShowMultiplayerMenu(title));
        Tap("left", "left");
        var hits = Shown().OfType<dc.h2d.Interactive>().Where(i => S.Peek(i, "onOver") != null).ToList();
        var join = hits.First(i => TextIn(Shown(), S.Number(i, "x"), S.Number(i, "y"), Convert.ToDouble(S.Peek(i, "w")), Convert.ToDouble(S.Peek(i, "h"))).StartsWith("Join game"));
        void Over(dc.h2d.Interactive hit) => ((HlAction<dc.hxd.Event>)S.Peek(hit, "onOver")!).Invoke(null!);
        Over(join);
        Check(On("Host game"), $"Hub, mouse: a mouse at rest does not take the selection from the gamepad ({Lit()})");
        // Bumped once, without reaching a button. Every rebuild under it sends another hover event.
        S.MouseX += 50;
        Frame();
        Over(join);
        Check(On("Host game"), $"Hub, mouse: and neither does one that was bumped before ({Lit()})");
        S.MouseX++;
        Over(join);
        Check(On("Join game"), $"Hub, mouse: a moving mouse does, also a slow one ({Lit()})");
        ((HlAction<dc.hxd.Event>)S.Peek(join, "onOut")!).Invoke(null!);
        Check(Lit() == "", $"Hub, mouse: no highlight stays behind the mouse ({Lit()})");
        Took();
        ((HlAction<dc.hxd.Event>)S.Peek(join, "onClick")!).Invoke(null!);
        Check(Took() == "ShowJoinTransportMenu", "Hub, mouse: a click works as before");
        Frame();
        Check(Lit() == "", $"Join page, mouse: opened with the mouse, nothing is highlighted ({Lit()})");
    }

    // C54. The exit and the slots button of the pair panel say when they end the connection.
    static void PairPanel()
    {
        var net = typeof(Lobby).GetField("<NetRef>k__BackingField", All)!;
        net.SetValue(null, Blank<NetNode>());
        foreach (bool ru in new[] { false, true })
        foreach (bool host in new[] { true, false })
        foreach (bool on in new[] { false, true })
        {
            (russian, pairOn, linked) = (ru, on, on);
            S.Texts["Back"] = ru ? "Назад" : "Back";
            S.Texts["Disconnect"] = ru ? "Отключиться" : "Disconnect";
            typeof(Lobby).GetField("_pairOptions", All)!.SetValue(null, true);
            Lobby._role = host ? NetRole.Host : NetRole.Client;
            Open(() => { if (host) Lobby.ShowHostStatusMenu(title); else Lobby.ShowClientWaitingMenu(title); });
            string label = $"Pair panel, {(host ? "host" : "guest")}, {(on ? "linked" : "not linked")}, {(ru ? "ru" : "en")}";
            var (exit, slots) = (on, ru) switch
            {
                (true, false) => ("Disconnect", "Leave: slots"), (true, true) => ("Отключиться", "Выйти: слоты"),
                (false, false) => ("Back", "Manual slots"), _ => ("Назад", "Ручные слоты")
            };
            // In full: the host has five buttons in this row.
            Check(Buttons().Any(b => b.Text == exit) && Buttons().Any(b => b.Text == slots),
                $"{label}: buttons \"{exit}\" and \"{slots}\" ({string.Join(" / ", Buttons().Select(b => b.Text))})");
            string Help(string text)
            {
                var button = Buttons().FirstOrDefault(b => b.Text == text);
                var hit = Shown().OfType<dc.h2d.Interactive>().FirstOrDefault(i => S.Peek(i, "onOver") != null && S.Number(i, "x") == button.X && S.Number(i, "y") == button.Y);
                if (hit == null) return "";
                S.MouseX += 40;
                ((HlAction<dc.hxd.Event>)S.Peek(hit, "onOver")!).Invoke(null!);
                Frame();
                var help = Hint();
                ((HlAction<dc.hxd.Event>)S.Peek(hit, "onOut")!).Invoke(null!);
                return help;
            }
            if (on)
            {
                // The partner has come back while the other player is still in the run. Without a word he waits at a page that
                // says "Checking history" for ever.
                string line = ru ? "Напарник ещё в забеге" : "Your partner is still in the run";
                string All() => TextIn(Shown(), 0, 0, S.Width, S.Height);
                Check(!All().Contains(line), $"{label}: nothing about a run while the partner is in the lobby");
                partnerPlays = true;
                Open(() => { if (host) Lobby.ShowHostStatusMenu(title); else Lobby.ShowClientWaitingMenu(title); });
                var shown = All();
                partnerPlays = false;
                Check(shown.Contains(line), $"{label}: the page says that the partner still plays ({string.Join(" / ", shown.Split(" | ").Where(t => t.Length > 40))})");
                Open(() => { if (host) Lobby.ShowHostStatusMenu(title); else Lobby.ShowClientWaitingMenu(title); });
            }
            string ends = ru ? "связь" : "connection", stays = ru ? "Вернуться в лобби" : "Return to the lobby";
            var exitHelp = Help(exit);
            Check(on ? exitHelp.Contains(ends, StringComparison.OrdinalIgnoreCase) : exitHelp == stays, $"{label}: exit hint \"{exitHelp}\"");
            var slotHelp = Help(slots);
            Check(slotHelp.Length > 0 && slotHelp.Contains(on ? ru ? "связь" : "connection" : ru ? "без прогресса" : "without pair", StringComparison.OrdinalIgnoreCase),
                $"{label}: slots hint \"{slotHelp}\"");
            foreach (bool useKeys in new[] { false, true })
            {
                pad = !useKeys;
                void Again()
                {
                    S.Keys.Clear(); S.Pads.Clear();
                    typeof(Lobby).GetField("_pairOptions", All)!.SetValue(null, true);
                    Open(() => { if (host) Lobby.ShowHostStatusMenu(title); else Lobby.ShowClientWaitingMenu(title); });
                }
                Again();
                Tap("cancel");
                var after = Took();
                // Returning to the lobby is one press. Ending the session is not.
                Check(on ? after == "" && On(exit) : after.StartsWith("ShowHostStatusMenu") || after.StartsWith("ShowClientWaitingMenu"),
                    $"{label}, {Device}: a short Cancel {(on ? "only selects the exit" : "returns to the lobby")} ({after}|{Lit()})");
                Again();
                Reach($"{label}, {Device}", on ? host ? 12 : 9 : 9);
                // One ordinary button of the panel, then the two that leave it.
                var (plain, does) = !on ? (ru ? "Включить" : "Turn on", "SelectPair") : (ru ? "Готов" : "Ready", "ToggleLocalReadyFromMenu");
                after = Go(plain) ? Press() : "not reached";
                Check(after == does, $"{label}, {Device}: confirm presses \"{plain}\" ({after})");
                Again();
                after = Go(slots) ? Press() : "not reached";
                Check(after == (on ? "DisconnectFromMenu,OpenMultiplayerSlotMenu" : "OpenMultiplayerSlotMenu"), $"{label}, {Device}: confirm on \"{slots}\" ({after})");
                if (on)
                {
                    Again();
                    Hold("cancel");
                    for (int i = 0; i < 6; i++) { Thread.Sleep(200); Frame(); }
                    after = Took();
                    Check(after == "DisconnectFromMenu", $"{label}, {Device}: Cancel held ends the connection once ({after})");
                }
                Again();
            }
            pad = true;
            if (on && !host && !ru)
            {
                // The notice about new run options is on the hint line until the player is ready again.
                optionsChanged = true;
                Open(() => Lobby.ShowClientWaitingMenu(title));
                Tap("down");
                Go("Ready");
                Check(Hint() == Changed, $"{label}: the notice stands on the hint line ({Hint()})");
                Tap("cancel");
                Check(On(exit) && Hint().Contains("connection") && Hint().Contains("hold Cancel"), $"{label}: the exit says over the notice what it ends and how ({Hint()})");
                Check(Help(slots).Contains("connection"), $"{label}: and so does the slots button under the mouse");
                Go("Ready");
                Check(Hint() == Changed, $"{label}: the notice comes back ({Hint()})");
                optionsChanged = false;
            }
        }
        (russian, pairOn, linked) = (false, false, false);
        S.Texts.Clear();
        PairPanelGoes();
        typeof(Lobby).GetField("_pairOptions", All)!.SetValue(null, false);
        net.SetValue(null, null);
        Lobby._role = NetRole.None;
    }

    // The partner keeps manual slots, so the lobby replaces the pair panel by itself. Both pages have the colours, the lobby
    // code and the difficulty.
    static void PairPanelGoes()
    {
        var options = typeof(Lobby).GetField("_pairOptions", All)!;
        Lobby._role = NetRole.Host;
        foreach (bool useKeys in new[] { false, true })
        {
            pad = !useKeys;
            options.SetValue(null, true);
            Open(() => Lobby.ShowHostStatusMenu(title));
            Go("Turn on");
            options.SetValue(null, false);
            Lobby.ShowHostStatusMenu(title);
            Frame();
            calls.Clear();
            Tap("confirm");
            var stray = Took();
            Check(stray == "" && On("Ready"), $"Pair panel goes away, {Device}: the lobby takes no press meant for the panel ({stray}|{Lit()})");
            Thread.Sleep(380);
            Check(Go("Ready") && Press() == "ToggleLocalReadyFromMenu", $"Pair panel goes away, {Device}: the next press counts");
            // A page that the player opened himself takes the next press at once.
            Go("Pair progress");
            Press();
            Tap("cancel");
            var back = Took();
            Check(back == "ShowHostStatusMenu" && On("Ready"), $"Pair panel opened by a press, {Device}: Cancel at once goes back ({back}|{Lit()})");
        }
        pad = true;
    }

    public static int Run()
    {
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Sink()).CreateLogger();
        Lobby._log = Serilog.Log.Logger;
        Install();
        foreach (bool withLayer in new[] { true, false })
        foreach (bool gamepad in new[] { true, false })
        {
            Layer(withLayer);
            pad = gamepad;
            foreach (var part in new Action[] { Pages, FriendListOrNot, Lan, LobbyPages, Notices, Controls })
            {
                try { part(); }
                catch (Exception ex) { Check(false, $"{part.Method.Name}, {Device}: {ex.GetBaseException()}"); }
                S.Keys.Clear(); S.Pads.Clear(); S.KeyPresses.Clear(); S.PadPresses.Clear();
                Lobby._inHostStatusMenu = Lobby._inClientWaitingMenu = false;
                Thread.Sleep(400);
            }
        }
        Layer(true);
        pad = true;
        foreach (var part in new Action[] { Mouse, PairPanel })
            try { part(); }
            catch (Exception ex) { Check(false, $"{part.Method.Name}: {ex.GetBaseException()}"); }
        Console.WriteLine($"MenuPad checks={checks} failed={failures}");
        return failures;
    }
    static void FriendListOrNot() { if (layer) FriendList(); else Namesakes(); }

    sealed class Sink : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent e)
        {
            if (e.Level >= Serilog.Events.LogEventLevel.Warning || Environment.GetEnvironmentVariable("MENU_LOG") == "1")
                Console.WriteLine("LOG " + e.Level + " " + e.RenderMessage() + (e.Exception is { } x ? " " + x : ""));
        }
    }
}
