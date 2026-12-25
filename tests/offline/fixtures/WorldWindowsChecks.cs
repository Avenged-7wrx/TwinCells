using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.tool;
using dc.ui;
using dc.ui.sel;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using static MenuScene;
using Console = System.Console;
using Process = dc.ui.Process;

// NET13-GAMEFIXF 1. A window that is open while its world ends. Two PCs, each with its own Main, worlds, heroes, windows and exclusive
// controls, one frame every 16 ms. The game's part follows the bytecode (the numbers are function ids of the pinned hlboot.dat): a window
// is a child of Main (#18961 op 4), Main.transition #5648 fades for 0.3 s and drops the world (#8397), the next one comes a frame later,
// and the update of a window reads its hero, its item and its source with the next key. The handlers of the mod are the ones that it
// subscribes at the start, the restart and the way to the title are its own code.
public static class WorldWindowsChecks
{
    sealed class Crash(string what) : Exception(what);
    sealed class Thing(string name) { internal readonly string Name = name; public override string ToString() => Name; }

    // What a hero has. It goes along to the next floor and not into the next run.
    sealed class Bag
    {
        internal readonly List<string> Held = new() { "sword", "bow" };
        internal string? Back = "hammer"; // the slot of the backpack
        internal int Gold = 500, Scrolls;
        internal string Skin = "own";
        internal bool Locked, Immortal;
    }

    sealed class Pc
    {
        internal string Name = "";
        internal bool Host;
        internal readonly ModEntry Mod = Blank<ModEntry>();
        internal readonly dc.Main Main = NewMain();
        internal readonly Controller Pad = New<Controller>();
        internal readonly dc.hl.types.ArrayObj Open = List(), Exclusive = List();
        internal Game? World;
        internal double Fade, Gap;
        internal string Next = "";
        internal int Worlds, Titles;
        internal string? Crashed;
        internal readonly List<string> Asked = new(); // every call of an end callback, with the world that was there
        internal Hero Hero => World!.hero;
        internal Bag Bag => World == null ? new Bag { Locked = true } : (Bag)Peek(Hero, "bag")!;
        internal List<string> Floor => (List<string>)Peek(World!.curLevel, "floor")!;
        internal IEnumerable<Process> Windows => Items(Open).OfType<Process>();
    }

    static dc.Main NewMain() { var main = New<dc.Main>(); Put(main, "options", New<dc.Options>()); return main; }
    static Pc host = null!, guest = null!;
    static int failures;
    static string row = "";
    static void Check(bool ok, string what)
    {
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {row}: {what}");
    }

    static dc.hl.types.ArrayObj List() { var a = New<dc.hl.types.ArrayObj>(); Put(a, "list", new List<object>()); return a; }
    static List<object> Items(dc.hl.types.ArrayObj a) => (List<object>)Peek(a, "list")!;
    public static bool ArrayAt(dc.hl.types.ArrayObj __instance, int __0, ref object? __result)
    { var l = Items(__instance); __result = __0 >= 0 && __0 < l.Count ? l[__0] : null; return false; }
    public static bool ArrayLength(dc.hl.types.ArrayBase __instance, ref int __result) { __result = Items((dc.hl.types.ArrayObj)__instance).Count; return false; }

    // ---- the game ----
    static readonly dc.pr._Game gameClass = New<dc.pr._Game>();
    static readonly dc.ui._Process processClass = New<dc.ui._Process>();
    static readonly dc._Boot bootClass = New<dc._Boot>();
    static readonly dc._Main mainClass = New<dc._Main>();
    static Pc at = null!;
    static void Use(Pc pc)
    {
        at = pc;
        Put(gameClass, "ME", pc.World); Put(processClass, "ALL", pc.Open); Put(mainClass, "ME", pc.Main);
        Put(Peek(bootClass, "ME")!, "controller", pc.Pad);
        typeof(ModEntry).GetProperty("Instance", All)!.SetValue(null, pc.Mod);
    }
    static T Need<T>(T? value, string field = "") where T : class => value ?? throw new Crash("Null access" + (field == "" ? "" : " ." + field));

    static Level NewLevel(Game world)
    {
        var level = New<Level>();
        Put(level, "game", world); Put(level, "entities", List()); Put(level, "scroller", New<dc.light.LightedLayers>()); Put(level, "floor", new List<string>());
        return level;
    }
    static T NewHero<T>(Game world) where T : Hero
    {
        var hero = New<T>(); var bag = New<Inventory>();
        Put(bag, "owner", hero); Put(bag, "items", List()); Put(hero, "inventory", bag);
        Put(world, "hero", hero); Put(hero, "_level", world.curLevel); Put(hero, "spr", ""); Put(hero, "bag", new Bag());
        return hero;
    }
    static void NewWorld(Pc pc)
    {
        var world = New<Game>(); var hud = New<HUD>(); var map = New<dc.ui.hud.MiniMap>();
        Put(hud, "minimap", map); Put(world, "hud", hud); Put(world, "curLevel", NewLevel(world));
        NewHero<Hero>(world);
        pc.World = world; pc.Worlds++;
        Use(pc);
    }
    static ControllerAccess Take(string id)
    {
        var access = New<ControllerAccess>(); var name = New<dc.String>();
        Put(name, "value", id + 7); Put(access, "id", name); Put(access, "parent", at.Pad);
        Items(at.Exclusive).Add(access);
        return access;
    }
    static void Give(ControllerAccess access) => Items(((dc.hl.types.ArrayObj)Peek(access.parent, "exclusiveList")!)).Remove(access); // #2433
    // Whether the hero of this PC hears his player: nothing else holds the controls (Controller.exclusiveId).
    static bool HeroHears(Pc pc) => Items(pc.Exclusive).Count == 0 && !pc.Bag.Locked;

    // Main.transition #5648. The old world goes on until the end of the fade: the mod lets nobody pause in a session.
    public static bool Launch(dc.Main __instance) { at.Fade = 0.3; at.Next = "run"; return false; }
    public static bool ToTitle() { at.Fade = 0.3; at.Next = "title"; return false; }
    // Process._dispose #623: out of the tree and its list first, then onDispose. Most windows show the HUD again there (#18956, #24658).
    static void NativeDispose(Process window)
    {
        Items(at.Open).Remove(window);
        if (Peek(window, "controller") is ControllerAccess held) Give(held);
        Put(window, "controller", null);
        if (at.World != null && window is not (FlaskGogglesUI or Confirmation or SpeedrunPopUp)) Need(at.World.hud);
        if (window is SpeedrunPopUp times && Peek(times, "onEndDone") is not true) ((HlAction)Peek(times, "onEnd")!)(); // #8273 ops 1-9
        if (window is dc.ui.pause.DefaultPause) ((HlAction?)Peek(window, "uponClosing"))?.Invoke(); // #34263 op 31
    }
    public static bool DisposeNow(dc.libs.Process __instance) { if (__instance is Process window) NativeDispose(window); return false; }
    public static bool Destroy(dc.libs.Process __instance) { Put(__instance, "destroyed", true); return false; }
    static dc.String Word(string text) { var word = New<dc.String>(); Put(word, "value", text); return word; }
    // DefaultPause.startSwapBackpack #34264: the weapon lies on the floor, and the end of the menu offers it (#37862).
    static void SwapNative(dc.ui.pause.DefaultPause menu)
    {
        var world = Need(at.World); var bag = at.Bag; var level = world.curLevel;
        Put(menu, "showHUDonClose", false);
        var drop = New<ItemDrop>(); var item = New<InventItem>();
        Put(item, "name", bag.Back); Put(item, "posID", -1); Put(drop, "item", item); Put(drop, "_level", level); Put(drop, "spr", ""); Put(drop, "destroyed", false);
        Items(level.entities).Add(drop); at.Floor.Add(bag.Back!); bag.Back = null;
        Put(menu, "uponClosing", new HlAction(() =>
        {
            Need(at.World?.hero); Need(Peek(level, "scroller"));
            var window = Offer<ReplaceItem>(at, item: drop);
        }));
    }
    public static bool HasBack(Inventory __instance, ref bool __result) { __result = ((Bag)Peek(Peek(__instance, "owner")!, "bag")!).Back != null; return false; }
    // Hero.applyItemPickEffect #2011, the part for a weapon. It asks the drop for its place on the screen.
    public static bool Pick(Hero __instance, dc.Entity __0, InventItem __1)
    {
        Need(Need(__0._level).scroller, "scaleX");
        var bag = (Bag)Peek(__instance, "bag")!;
        if (__1.posID != 2) bag.Held.Add((string)Peek(__1, "name")!);
        else if (bag.Back != null) throw new Crash("You can't stock Weapon in full backpack.");
        else bag.Back = (string)Peek(__1, "name")!;
        return false;
    }
    public static bool DestroyEntity(dc.Entity __instance)
    {
        Put(__instance, "destroyed", true);
        if (__instance is ItemDrop drop && Peek(drop, "item") is InventItem item) ((List<string>)Peek(Need(drop._level), "floor")!).Remove((string)Peek(item, "name")!);
        return false;
    }
    // TierSelect.validate #19001: the source is only asked for its place on the screen (#749).
    public static bool Validate(TierSelect __instance)
    {
        var from = Need(__instance.sourceEnt); var hero = __instance.hero;
        if (Peek(from, "spr") == null) Need(Need(from._level).scroller, "scaleX");
        Need(Need(hero._level).scroller, "scaleX"); // Hero.applyItemPickEffect asks the hero for his place, too
        ((Bag)Peek(hero, "bag")!).Scrolls++;
        Need(at.World).resume();
        if (Peek(__instance, "controller") is ControllerAccess held) Give(held); // it closes behind a tween
        Put(__instance, "controller", null); Put(__instance, "destroyed", true);
        return false;
    }
    static int optionsSaved;
    public static bool SaveOptions() { optionsSaved++; return false; }
    public static bool Resume(Game __instance) { Put(__instance, "wasModalPause", false); return false; }
    public static bool UnlockHero(Hero __instance) { ((Bag)Peek(__instance, "bag")!).Locked = false; return false; }
    // #24657, #24679 and #25398. The tailor and the architect start a scene of their own on their floor.
    static int scenes;
    public static bool CloseShop(GridSelector __instance)
    {
        if (__instance is SkinSelector tailor)
        {
            ((Bag)Peek(Need(at.World).hero, "bag")!).Skin = "own";
            if (tailor.skinner != null) scenes++;
        }
        if (__instance is BossRushStatueSelector { architect: not null }) scenes++;
        __instance.onClose?.Invoke();
        if (Peek(__instance, "controller") is ControllerAccess held) Give(held);
        Put(__instance, "controller", null);
        at.World?.resume();
        Put(__instance, "destroyed", true);
        return false;
    }
    public static bool LeaveGoggles(dc.en.inter.FlaskGoggles __instance)
    {
        Put(__instance, "isActivated", false);
        Give((ControllerAccess)Peek(__instance, "controller")!);
        ((Bag)Peek(at.Hero, "bag")!).Immortal = false; // the hero hears again 0.2 s later, by the delayer of this entity
        Put(__instance.ui, "destroyed", true);
        return false;
    }

    static readonly MethodInfo Subscriber = typeof(ModEntry).GetMethods(All).Single(m => m.Name.EndsWith("OnAdvancedModuleInitializing", StringComparison.Ordinal));
    // The handler that the mod adds to an event of the game at its start.
    static MethodInfo? Handler(string name, Type owner)
    {
        MethodInfo? last = null;
        foreach (var op in PatchProcessor.GetOriginalInstructions(Subscriber))
        {
            if (op.opcode == OpCodes.Ldftn) last = (MethodInfo)op.operand;
            if (op.operand is MethodInfo { IsSpecialName: true } add && add.Name == "add_" + name && add.DeclaringType == owner) return last;
        }
        return null;
    }
    static T? Bind<T>(string name) where T : Delegate =>
        Handler(name, typeof(T).DeclaringType!) is { } m ? (T)Delegate.CreateDelegate(typeof(T), m.IsStatic ? null : at.Mod, m) : null;
    static void Swap(Pc pc, dc.ui.pause.DefaultPause menu)
    {
        Use(pc);
        if (Bind<dc.ui.pause.Hook_DefaultPause.hook_startSwapBackpack>("startSwapBackpack") is { } mod) mod(SwapNative, menu); else SwapNative(menu);
    }

    // Game.onDispose #677, behind the rooms and heroes of the world, which are its children.
    static void EndNative(Pc pc)
    {
        var world = pc.World!;
        DropLevel(world.curLevel);
        Put(world.hero, "_level", null); Put(world.hero, "spr", null);
        Hook_Game.orig_onDispose orig = game =>
        {
            foreach (var popup in pc.Windows.OfType<ModalPopUp>().ToArray()) Put(popup, "destroyed", true);
            Put(game, "hud", null);
            if (ReferenceEquals(Peek(gameClass, "ME"), game)) { Put(gameClass, "ME", null); pc.World = null; }
        };
        if (Bind<Hook_Game.hook_onDispose>("onDispose") is { } mod) mod(orig, world); else orig(world);
    }
    static void DropLevel(Level level)
    {
        foreach (var entity in Items(level.entities)) { Put(entity, "_level", null); Put(entity, "spr", null); }
        Put(level, "scroller", null); // #2355 op 206
    }
    // Game.loadMainLevel #656: the save of the way (op 474), then the old floor goes (op 845) and the new one starts (op 1563).
    static readonly List<string> saved = new(), packed = new();
    static void LoadFloor(Pc pc, string floor = "")
    {
        Use(pc);
        Hook_Game.orig_loadMainLevel orig = (world, _, _, _, _) =>
        {
            Put(world.hero, "_level", null); // Hero.clean, op 466
            saved.Add($"{string.Join("+", pc.Bag.Held)} {pc.Bag.Gold} {pc.Bag.Scrolls}"); packed.Add(pc.Bag.Back ?? "empty");
            // Richter's castle has a hero of its own (ops 481-539).
            if (floor == "RichterCastle" && world.hero is not dc.en.hero.Richter) NewHero<dc.en.hero.Richter>(world);
            else if (floor != "RichterCastle" && world.hero is dc.en.hero.Richter) NewHero<Hero>(world);
            var old = world.curLevel; DropLevel(old);
            Put(world, "curLevel", NewLevel(world)); Put(world.hero, "_level", world.curLevel);
            Enter(pc);
        };
        if (Bind<Hook_Game.hook_loadMainLevel>("loadMainLevel") is { } mod) mod(orig, pc.World!, null!, Word(floor), default, null);
        else orig(pc.World!, null!, null!, default, null);
    }
    // Game.activateSubLevel #663. The old room is only hidden.
    static void Enter(Pc pc, Level? room = null)
    {
        Hook_Game.orig_activateSubLevel orig = (world, _, _, _, _) =>
        {
            if (room != null) { Put(world, "curLevel", room); Put(world.hero, "_level", room); }
        };
        Bind<Hook_Game.hook_activateSubLevel>("activateSubLevel")!(orig, pc.World!, null!, null, default, default);
    }

    static void Frame(Pc pc)
    {
        if (pc.Crashed != null) return;
        Use(pc);
        try
        {
            bool over = pc.Fade > 0 && (pc.Fade -= 0.016) <= 0;
            if (pc.World == null && pc.Next != "" && (pc.Gap -= 0.016) <= 0)
            {
                if (pc.Next == "run") NewWorld(pc); else pc.Titles++;
                pc.Next = "";
            }
            foreach (var window in pc.Windows.Where(w => Peek(w, "destroyed") is true).ToArray()) NativeDispose(window); // children of Main first
            if (over) { pc.Gap = 0.4; EndNative(pc); Use(pc); } // the loading screen
        }
        catch (Crash crash) { pc.Crashed = crash.Message; }
    }
    static void Both(double seconds, Action? also = null)
    {
        for (double t = 0; t < seconds; t += 0.016) { Frame(host); Frame(guest); also?.Invoke(); }
    }
    static void Restart(Pc pc) { Use(pc); LobbySession.RestartCurrentWorldWithLoading(pc.World!, Blank<dc.LaunchMode.NewGame>()); }
    static void Leave(Pc pc) { Use(pc); LobbySession.ForceExitToMainMenu(); }

    // ---- windows ----
    static T OpenWindow<T>(Pc pc, string access) where T : Process
    {
        Use(pc);
        var window = New<T>();
        Put(window, "destroyed", false); Put(window, "parent", pc.Main); Put(window, "controller", Take(access));
        Items(pc.Open).Add(window);
        Put(pc.World!, "wasModalPause", true);
        return window;
    }
    // Hero.pickItem #2008 with two full hands, at a drop or a shop: the closure #18933 is the end of the choice.
    static T Offer<T>(Pc pc, int price = 0, ItemDrop? item = null) where T : Process
    {
        var window = OpenWindow<T>(pc, "replaceItem");
        var hero = pc.Hero; var bag = pc.Bag; var drop = item ?? New<ItemDrop>();
        string name = item == null ? "axe" : (string)Peek(item.item, "name")!;
        if (item == null) { Put(drop, "_level", pc.World!.curLevel); Put(drop, "spr", ""); Items(pc.World.curLevel.entities).Add(drop); pc.Floor.Add(name); }
        Put(window, "source", drop);
        Put(window, "endCb", new HlAction<bool>(taken =>
        {
            pc.Asked.Add($"{taken}@{(ReferenceEquals(pc.World?.hero, hero) ? "his world" : "no world of his")}");
            if (taken) { bag.Held.Add(name); bag.Gold -= price; ((List<string>)Peek(Need(hero._level), "floor")!).Remove(name); }
            Need(Need(hero._level).game.hud, "show"); // ops 240-249
        }));
        return window;
    }
    static bool Showing(Pc pc, Process window) => Items(pc.Open).Contains(window);
    static void Shut(Process window) { if (Peek(window, "controller") is ControllerAccess held) Give(held); Put(window, "controller", null); Put(window, "destroyed", true); }
    // One key for the window that has the controls. All of these reads are unguarded in the game.
    static void Press(Pc pc, bool confirm)
    {
        if (pc.Crashed != null) return;
        Use(pc);
        var window = pc.Windows.LastOrDefault(w => Peek(w, "controller") != null && Peek(w, "destroyed") is not true);
        if (window == null) return;
        try
        {
            switch (window)
            {
                case ReplaceItem or ReplaceSingleItem or ReplaceItemWithDual: // #18959
                    var done = (HlAction<bool>)Peek(window, "endCb")!;
                    if (confirm)
                    {
                        var bag = (Bag)Peek(Need(Need(pc.World).hero), "bag")!; // onValidate #18951
                        if (!bag.Held.Remove("sword")) throw new Crash("Null access"); // dropAndUpdateItem of an item that is not his
                        var level = Need(((dc.Entity)Peek(window, "source")!)._level);
                        ((List<string>)Peek(level, "floor")!).Add("sword");
                        done(true);
                    }
                    pc.World?.resume();
                    Shut(window);
                    done(false);
                    break;
                case TierSelect scroll:
                    if (!confirm) break;
                    if (!ReferenceEquals(Need(pc.World).hero, scroll.hero)) throw new Crash("a hero of the old world picks");
                    scroll.validate();
                    break;
                case Pause: // #34265 op 732: the weapons of the hero who is there now
                    if (confirm) Need(Need(pc.World).hero); else { pc.World?.resume(); Shut(window); }
                    break;
                case Confirmation question: // #6542
                    if (confirm) question.onValidate?.Invoke(); else question.onCancel?.Invoke();
                    Shut(window);
                    break;
                default: // a perk, a blueprint, a colour: for the hero, the cells and the shop of its world
                    if (confirm)
                    {
                        Need(pc.World);
                        if (!ReferenceEquals(Peek(window, "world"), pc.World)) throw new Crash("it acts on the old world");
                        if (Peek(window, "source") is dc.Entity shop) Need(Need(shop._level).scroller, "scaleX");
                    }
                    else Shut(window);
                    break;
            }
        }
        catch (Crash crash) { pc.Crashed = crash.Message; }
    }

    static readonly (string Name, Func<Pc, Process> Open)[] Swaps =
    {
        ("swap", pc => Offer<ReplaceItem>(pc)), ("swap one", pc => Offer<ReplaceSingleItem>(pc)), ("swap two hands", pc => Offer<ReplaceItemWithDual>(pc)),
    };
    static T Shop<T>(Pc pc) where T : Process
    {
        var window = OpenWindow<T>(pc, "shop");
        var npc = New<Interactive>(); Put(npc, "_level", pc.World!.curLevel); Items(pc.World.curLevel.entities).Add(npc);
        Put(window, "world", pc.World); Put(window, "source", npc);
        return window;
    }
    // The other windows that a run can open, by the constructors that name Main as their parent.
    static readonly (string Name, Func<Pc, Process> Open)[] Shops =
    {
        ("mutations", Shop<PerkSelect>), ("aspects", Shop<AspectSelect>), ("legendary forge", Shop<ForgeLegendary>), ("forge", Shop<ForgeUnderground>),
        ("collector", Shop<CollectorPanel>), ("reward", Shop<RewardPopup>), ("statistics", Shop<StatsPanel>), ("heads", Shop<HeadSelector>),
        ("boss selection", Shop<BossSelector>), ("question at a door", pc => Ask(pc, null)),
    };
    static Confirmation Ask(Pc pc, Process? from)
    {
        var window = OpenWindow<Confirmation>(pc, "confirmation");
        var world = pc.World;
        Put(window, "from", from);
        Put(window, "onValidate", new HlAction(() => { if (!ReferenceEquals(Need(pc.World), world)) throw new Crash("a question of the old world is answered"); }));
        Put(window, "onCancel", new HlAction(() => { }));
        return window;
    }

    static void Fresh()
    {
        static Pc Make(string name, bool isHost)
        {
            var pc = new Pc { Name = name, Host = isHost };
            Put(pc.Pad, "exclusiveList", pc.Exclusive);
            typeof(ModEntry).GetField("_netRole", All)!.SetValue(pc.Mod, isHost ? NetRole.Host : NetRole.Client);
            NewWorld(pc);
            return pc;
        }
        host = Make("host", true); guest = Make("guest", false);
        saved.Clear(); packed.Clear(); scenes = optionsSaved = 0;
    }

    // Both ways out of a run that every restart, death, Continue, rejoin and lost line takes in the end.
    static void WorldEnds()
    {
        foreach (var (way, end, lag) in new (string, Action<Pc>, double)[] { ("partner restarts, 30 ms", Restart, 0.030), ("partner restarts, 120 ms", Restart, 0.120),
            ("both dead, 250 ms", Restart, 0.250), ("the session ends", Leave, 0.120) })
            foreach (bool hosts in new[] { true, false })
                foreach (var (name, open) in Swaps)
                    foreach (bool confirm in new[] { true, false })
                    {
                        Fresh();
                        var seat = hosts ? host : guest; var other = hosts ? guest : host;
                        row = $"{way}, {name} of the {seat.Name}, {(confirm ? "Confirm" : "Back")}";
                        var window = open(seat);
                        Both(0.5);
                        // Every restart runs on the host first and reaches the guest one way later.
                        end(host); Both(lag); end(guest); Both(1.5);
                        bool gone = !Showing(seat, window);
                        Press(seat, confirm); Both(0.5);
                        bool there = way == "the session ends" ? seat.Titles == 1 : seat.Worlds == 2 && seat.World != null;
                        Check(seat.Crashed == null && other.Crashed == null && there, $"the next key does not close the game ({seat.Crashed ?? "alive"})");
                        Check(gone && (seat.World == null ? Items(seat.Exclusive).Count == 0 : HeroHears(seat)), "the window is gone and the new hero has the controls");
                        Check(seat.Asked.All(a => a.EndsWith("his world")) && !seat.Asked.Any(a => a.StartsWith("True")), $"nobody asks the old hero ({string.Join(" ", seat.Asked)})");
                        if (seat.World != null) Check(string.Join("+", seat.Bag.Held) == "sword+bow" && seat.Bag.Gold == 500, "the new hero has his own things");
                    }
    }
    // A player who hammers the key from the restart on. The old world still runs while the screen fades, so the swap can come through there.
    static void Hammered()
    {
        foreach (bool hosts in new[] { true, false })
            foreach (bool confirm in new[] { true, false })
                for (int start = 0; start <= 24; start++)
                {
                    Fresh();
                    var seat = hosts ? host : guest;
                    var window = Offer<ReplaceItem>(seat);
                    int frame = 0;
                    Restart(host); Restart(guest);
                    Both(1.5, () => { if (frame++ >= start) Press(seat, confirm); });
                    // The window that opens in the fade itself.
                    if (seat.Crashed == null && !Showing(seat, window) && string.Join("+", seat.Bag.Held) == "sword+bow") continue;
                    row = $"hammered from frame {start}, {seat.Name}, {(confirm ? "Confirm" : "Back")}";
                    Check(false, $"{seat.Crashed ?? "alive"}, he holds {string.Join("+", seat.Bag.Held)}"); return;
                }
        row = "hammered"; Check(true, "a key in any frame of a restart is safe");
        Fresh(); row = "opened in the fade";
        Restart(host); Restart(guest); Both(0.2);
        var late = Offer<ReplaceItem>(guest); Both(1.5); Press(guest, true); Both(0.2);
        Check(guest.Crashed == null && !Showing(guest, late), $"it ends with that world ({guest.Crashed ?? "alive"})");
    }
    static void OtherWindows()
    {
        foreach (var (name, open) in Shops.Concat(new (string, Func<Pc, Process>)[] {
            ("scroll choice", pc => { var w = OpenWindow<TierSelect>(pc, "tier"); Put(w, "sourceEnt", New<dc.en.inter.ItemDrop>()); Put(w, "hero", pc.Hero); return w; }),
            ("wardrobe", Shop<SkinSelector>), ("pause menu", pc => OpenWindow<dc.ui.pause.DefaultPause>(pc, "pause")), ("run page", pc => OpenWindow<GameInfos>(pc, "pause")),
            ("options", pc => OpenWindow<Options>(pc, "options")), ("restart question", pc => Ask(pc, OpenWindow<dc.ui.pause.DefaultPause>(pc, "pause"))),
            ("speedrun times", pc => { var w = OpenWindow<SpeedrunPopUp>(pc, "times"); Put(w, "onEnd", new HlAction(() => pc.Asked.Add("the old scene goes on@"))); return w; }) }))
            foreach (bool hosts in new[] { true, false })
            {
                Fresh();
                var seat = hosts ? host : guest;
                row = $"restart, {name} of the {seat.Name}";
                var window = open(seat);
                Restart(host); Both(0.12); Restart(guest); Both(1.5);
                bool gone = !Showing(seat, window) && !seat.Windows.Any();
                Press(seat, true); Both(0.2);
                Check(seat.Crashed == null && gone && HeroHears(seat) && seat.Asked.Count == 0, $"it ends with its world ({seat.Crashed ?? "alive"} {string.Join(" ", seat.Asked)})");
            }
        foreach (bool hosts in new[] { true, false })
        {
            foreach (var (way, end, times) in new (string, Action<Pc>, int)[] { ("restart", Restart, 1), ("the session ends", Leave, 1), ("next floor", p => LoadFloor(p), 0) })
            {
                // Their Back writes the settings to the disk (#34456).
                Fresh(); var seat = hosts ? host : guest; row = $"{way}, options of the {seat.Name}";
                var options = OpenWindow<Options>(seat, "options");
                end(host); end(guest); Both(1.5);
                Check(seat.Crashed == null && optionsSaved == times && Showing(seat, options) == (times == 0), $"what the player has set there is kept, saved {optionsSaved} times");
            }
            Fresh(); row = "restart without options"; Restart(host); Restart(guest); Both(1.5);
            Check(optionsSaved == 0, "nothing is written");
        }
        Fresh(); row = "a window of the new run";
        Offer<ReplaceItem>(guest); Restart(host); Restart(guest); Both(1.0);
        var own = Offer<ReplaceItem>(guest); Both(2);
        Check(Showing(guest, own) && Peek(own, "destroyed") is not true, "it stays open");
        Press(guest, true); Both(0.2);
        Check(guest.Crashed == null && string.Join("+", guest.Bag.Held) == "bow+axe" && string.Join("+", guest.Floor) == "sword", $"and works ({guest.Crashed ?? "alive"})");
        Fresh(); row = "controller disconnected";
        var note = OpenWindow<Confirmation>(guest, "confirmation"); Put(note, "onValidate", new HlAction(() => { }));
        Restart(host); Restart(guest); Both(1.5);
        Check(Showing(guest, note), "the note of the console stays, it belongs to no world");
    }
    // "Swap the backpack weapon". The player's own weapon lies on the floor while the game asks him.
    static void Backpack()
    {
        foreach (bool hosts in new[] { true, false })
            foreach (string way in new[] { "next floor", "next room", "restart" })
                foreach (string when in new[] { "the menu fades out", "the choice is open", "he has declined it", "the partner has taken it" })
                {
                    Fresh();
                    var seat = hosts ? host : guest; var old = seat.World!.curLevel;
                    row = $"{way}, the backpack weapon of the {seat.Name}, {when}";
                    var menu = OpenWindow<dc.ui.pause.DefaultPause>(seat, "pause");
                    Swap(seat, menu);
                    var drop = Items(old.entities).OfType<ItemDrop>().Single();
                    if (when != "the menu fades out") { Put(menu, "destroyed", true); Both(0.05); }
                    if (when == "he has declined it") { Press(seat, false); Both(0.1); }
                    if (when == "the partner has taken it") { Use(seat); DestroyEntity(drop); }
                    foreach (var pc in new[] { host, guest }) if (way == "next room") { Use(pc); Enter(pc, NewLevel(pc.World!)); } else if (way == "next floor") LoadFloor(pc); else Restart(pc);
                    if (when == "the menu fades out") Put(menu, "destroyed", true);
                    Both(way == "restart" ? 1.5 : 0.1);
                    bool gone = !seat.Windows.Any();
                    Press(seat, true); Both(0.2);
                    Check(seat.Crashed == null && gone && HeroHears(seat) && string.Join("+", seat.Bag.Held) == "sword+bow", $"no window of the old floor is there ({seat.Crashed ?? "alive"}, {string.Join(" ", seat.Windows.Select(w => w.GetType().Name))})");
                    if (way == "restart") { Check(seat.Bag.Back == "hammer", "the new hero has his own things"); continue; }
                    bool back = way == "next floor" && when is "the menu fades out" or "the choice is open" && way == "next floor", taken = when == "the partner has taken it";
                    var left = (List<string>)Peek(old, "floor")!;
                    Check(seat.Bag.Back == (back ? "hammer" : null) && string.Join("+", left) == (back || taken ? "" : "hammer") && Peek(drop, "destroyed") is true == (back || taken),
                        $"{(back ? "it is in the backpack again" : taken ? "it is his now, and not doubled" : "it lies where Back leaves it")} ({seat.Bag.Back ?? "empty"}, left behind {string.Join("+", left)})");
                    if (way == "next floor") Check(packed[hosts ? 0 : 1] == (back ? "hammer" : "empty"), $"and so it is in the save of the way ({packed[hosts ? 0 : 1]})");
                    if (when == "the menu fades out") Check(Peek(menu, "showHUDonClose") is true, "the menu shows the HUD again itself");
                    if (!back) continue;
                    // The next floor has nothing to give back.
                    LoadFloor(host); LoadFloor(guest); Both(0.1);
                    Check(seat.Crashed == null && seat.Bag.Back == "hammer" && seat.Floor.Count == 0, "once");
                }
    }
    static TierSelect Scroll(Pc pc)
    {
        var scroll = OpenWindow<TierSelect>(pc, "tier"); var drop = New<ItemDrop>(); var tiers = List();
        for (int i = 0; i < 3; i++) { var tier = New<TierInfo>(); var item = New<InventItem>(); Put(item, "name", new[] { "brutality", "tactics", "survival" }[i]); Put(tier, "ii", item); Items(tiers).Add(tier); }
        Put(drop, "_level", pc.World!.curLevel); Items(pc.World.curLevel.entities).Add(drop);
        Put(scroll, "sourceEnt", drop); Put(scroll, "hero", pc.Hero); Put(scroll, "tiers", tiers); Put(scroll, "curTierId", 1);
        return scroll;
    }
    static void Scrolls()
    {
        foreach (bool hosts in new[] { true, false })
            foreach (bool into in new[] { true, false })
            {
                // Richter's castle takes the hero away. This window has no Back, and Confirm would ask a hero without a floor.
                Fresh(); var seat = hosts ? host : guest;
                row = $"{(into ? "into" : "out of")} Richter's castle, scroll choice of the {seat.Name}";
                if (!into) foreach (var pc in new[] { host, guest }) NewHero<dc.en.hero.Richter>(pc.World!);
                var scroll = Scroll(seat); var finder = seat.Bag;
                LoadFloor(host, into ? "RichterCastle" : "Out"); LoadFloor(guest, into ? "RichterCastle" : "Out");
                Both(0.2); Press(seat, true); Both(0.2);
                Check(seat.Crashed == null && !Showing(seat, scroll) && HeroHears(seat), $"the window is gone with the hero ({seat.Crashed ?? "alive"})");
                Check(finder.Scrolls == 1 && saved[hosts ? 0 : 1].EndsWith(" 1") && seat.Bag.Scrolls == 0, $"and the scroll counts once for the one who has found it, also in the save ({finder.Scrolls}, {saved[hosts ? 0 : 1]})");
            }
        // Manual slots: the game writes its own hero. A pair has its own record of him (PairRunEnd).
        Fresh(); row = "a save while the scroll choice is open";
        Scroll(host); Use(host);
        var hero = host.Hero; var bag = Items(hero.inventory.items);
        (hero.brutalityTier, hero.life, hero.maxLife, hero.oldLife, hero.bonusLife, hero.curRally) = (1, 57, 100, 57, 5, 8.5);
        string wrote = "";
        var user = New<dc.User>(); Put(user, "mainGame", host.World);
        typeof(ModEntry).GetMethod("SaveWorld", All)!.Invoke(host.Mod, new object[] { (Hook__Save.orig_save)((_, _) =>
            wrote = $"{string.Join("+", bag.Cast<InventItem>().Select(i => Peek(i, "name")))} {hero.brutalityTier} {hero.life}/{hero.maxLife}"), user, false });
        Check(wrote == "tactics 2 85/150", $"it has the highlighted colour ({wrote})");
        Check(bag.Count == 0 && (hero.brutalityTier, hero.life, hero.maxLife, hero.oldLife, hero.bonusLife, hero.curRally) == (1, 57, 100, 57, 5, 8.5), "the game goes on without it");
        Press(host, true);
        Check(host.Bag.Scrolls == 1, "until the player confirms");
    }
    // Hero.computeTiers #1961
    public static bool Tiers(Hero __instance)
    {
        int scrolls = Items(__instance.inventory.items).Count; double share = (double)__instance.life / __instance.maxLife;
        (__instance.brutalityTier, __instance.maxLife, __instance.bonusLife) = (1 + scrolls, 100 + 50 * scrolls, 0);
        __instance.curRally = __instance.life = __instance.oldLife = (int)(share * __instance.maxLife);
        return false;
    }
    public static bool PushItem(dc.hl.types.ArrayObj __instance, object __0, ref int __result) { Items(__instance).Add(__0); __result = Items(__instance).Count; return false; }
    public static bool RemoveItem(dc.hl.types.ArrayObj __instance, object __0, ref bool __result) { __result = Items(__instance).Remove(__0); return false; }

    // FlaskGoggles has no dispose of its own.
    static Process Goggles(Pc pc)
    {
        var ui = OpenWindow<FlaskGogglesUI>(pc, "none"); Give((ControllerAccess)Peek(ui, "controller")!); Put(ui, "controller", null);
        var goggles = New<dc.en.inter.FlaskGoggles>();
        Put(goggles, "isActivated", true); Put(goggles, "ui", ui); Put(goggles, "controller", Take("flaskGoggles")); Put(goggles, "_level", pc.World!.curLevel);
        Items(pc.World.curLevel.entities).Add(goggles);
        pc.Bag.Locked = pc.Bag.Immortal = true;
        return ui;
    }
    static void Seen()
    {
        Fresh(); row = "goggles, restart";
        var ui = Goggles(guest); Restart(host); Restart(guest); Both(1.5);
        Check(guest.Crashed == null && !Showing(guest, ui) && HeroHears(guest), "the hero of the next run hears his player");
        Fresh(); row = "goggles, the host builds the floor again";
        ui = Goggles(guest); LoadFloor(host); LoadFloor(guest); Both(0.5);
        Check(guest.Crashed == null && !Showing(guest, ui) && HeroHears(guest) && !guest.Bag.Immortal, "the hero hears his player and can be hurt");
    }

    static void Floors()
    {
        foreach (var (way, room) in new[] { ("next floor", false), ("next room", true) })
            foreach (bool hosts in new[] { true, false })
                foreach (int price in new[] { 0, 300 })
                    foreach (var (name, open) in new (string, Func<Pc, int, Process>)[] { ("swap", (p, c) => Offer<ReplaceItem>(p, c)), ("swap one", (p, c) => Offer<ReplaceSingleItem>(p, c)), ("swap two hands", (p, c) => Offer<ReplaceItemWithDual>(p, c)) })
                    {
                        Fresh();
                        var seat = hosts ? host : guest;
                        row = $"{way}, {name} of the {seat.Name}{(price == 0 ? "" : " in a shop")}";
                        var window = open(seat, price); var old = seat.World!.curLevel;
                        Both(0.1);
                        foreach (var pc in new[] { host, guest }) if (room) { Use(pc); Enter(pc, NewLevel(pc.World!)); } else LoadFloor(pc);
                        bool gone = !Showing(seat, window);
                        Both(0.1); Press(seat, true); Both(0.2);
                        var left = (List<string>)Peek(old, "floor")!;
                        Check(seat.Crashed == null && gone && HeroHears(seat), $"the window is gone before the way is over ({seat.Crashed ?? "alive"})");
                        Check(seat.Asked.SequenceEqual(new[] { "False@his world" }), $"it is declined once, by the hero who goes on ({string.Join(" ", seat.Asked)})");
                        Check(string.Join("+", seat.Bag.Held) == "sword+bow" && seat.Bag.Gold == 500 && string.Join("+", left) == "axe", $"nothing is lost, doubled or paid ({string.Join("+", seat.Bag.Held)}, {seat.Bag.Gold}, left behind {string.Join("+", left)})");
                        if (!room) Check(saved.All(s => s == "sword+bow 500 0"), $"nor in the save of the way ({string.Join(" | ", saved)})");
                        Check(Peek(seat.World!, "wasModalPause") is not true, "the world is no longer dimmed");
                    }
        foreach (var (name, open) in Shops)
        {
            Fresh(); row = $"next floor, {name}";
            var window = open(guest);
            LoadFloor(host); LoadFloor(guest);
            bool gone = !Showing(guest, window);
            Press(guest, true); Both(0.2);
            Check(guest.Crashed == null && gone && HeroHears(guest), $"it closes with its shop ({guest.Crashed ?? "alive"})");
        }
        Fresh(); row = "next floor, wardrobe";
        var tailor = Shop<SkinSelector>(guest); Put(tailor, "skinner", New<dc.en.inter.Skinner>()); guest.Bag.Skin = "tried on";
        LoadFloor(host); LoadFloor(guest);
        Check(!Showing(guest, tailor) && guest.Bag.Skin == "own" && scenes == 0, $"the hero wears his own skin again, and no scene of the tailor starts in the middle of the way ({guest.Bag.Skin}, {scenes})");

        Fresh(); row = "next floor, scroll choice";
        var scroll = OpenWindow<TierSelect>(guest, "tier"); var drop = New<dc.en.inter.ItemDrop>();
        Put(drop, "_level", guest.World!.curLevel); Items(guest.World.curLevel.entities).Add(drop); Put(scroll, "sourceEnt", drop); Put(scroll, "hero", guest.Hero);
        LoadFloor(host); LoadFloor(guest);
        Both(0.2); Press(guest, true); Both(0.2);
        Check(guest.Crashed == null && guest.Bag.Scrolls == 1 && HeroHears(guest), $"the scroll is in no pocket yet, so the hero chooses on the new floor, once ({guest.Crashed ?? "alive"}, {guest.Bag.Scrolls})");

        Fresh(); row = "next floor, pause menu";
        var pause = OpenWindow<dc.ui.pause.DefaultPause>(guest, "pause"); var question = Ask(guest, pause);
        LoadFloor(host); LoadFloor(guest); Both(0.2);
        Check(Showing(guest, pause) && Showing(guest, question) && guest.Crashed == null, "it shows the hero, who is the same, and stays");

        Fresh(); row = "next floor, swap that is just closing";
        var closing = Offer<ReplaceItem>(guest); Press(guest, true); Put(closing, "destroyed", false); // its tween still runs
        int asked = guest.Asked.Count;
        LoadFloor(host); LoadFloor(guest); Both(0.2);
        Check(guest.Asked.Count == asked && string.Join("+", guest.Bag.Held) == "bow+axe" && guest.Crashed == null, $"the choice that was made counts once ({string.Join(" ", guest.Asked)})");

        Fresh(); row = "next floor, full map";
        Put(guest.World!.hud.minimap, "isFullscreen", true); Put(guest.World, "wasModalPause", true);
        LoadFloor(host); LoadFloor(guest);
        Check(mapsClosed == 1, "the map of the old floor is folded");
    }
    static int mapsClosed;
    static bool Fold(HUD hud, bool open, Ref<bool> show) { if (!open) { mapsClosed++; Put(hud.minimap, "isFullscreen", false); at.World?.resume(); } return true; }
    static void Released(ControllerAccess access, Ref<bool> keepTimer) => Give(access);
    // A Ref argument has no detour, so the calls of the mod are redirected.
    public static IEnumerable<CodeInstruction> Redirected(IEnumerable<CodeInstruction> code)
    {
        foreach (var op in code)
        {
            string? target = op.operand is not MethodInfo method ? null : method.Name == "dispose" && method.DeclaringType == typeof(ControllerAccess) ? nameof(Released) :
                method.Name == "fullscreenMap" ? nameof(Fold) : null;
            if (target != null) (op.opcode, op.operand) = (OpCodes.Call, typeof(WorldWindowsChecks).GetMethod(target, All)!);
            yield return op;
        }
    }

    static void Install()
    {
        var own = typeof(WorldWindowsChecks);
        Prefix(typeof(dc.hl.types.ArrayObj).GetMethod("getDyn"), nameof(ArrayAt), own);
        Prefix(typeof(dc.hl.types.ArrayBase).GetProperty("length")!.GetMethod, nameof(ArrayLength), own);
        Static(typeof(Game), "Class", gameClass); Fields(typeof(dc.pr._Game), "ME");
        Static(typeof(Process), "Class", processClass); Fields(typeof(dc.ui._Process), "ALL");
        Static(typeof(dc.Boot), "Class", bootClass); Fields(typeof(dc._Boot), "ME"); Put(bootClass, "ME", New<dc.Boot>());
        Static(typeof(dc.Main), "Class", mainClass); Fields(typeof(dc._Main), "ME");
        Fields(typeof(dc.Boot), "controller"); Fields(typeof(Controller), "exclusiveList"); Fields(typeof(ControllerAccess), "parent", "id");
        Fields(typeof(dc.libs.Process), "destroyed", "parent");
        Fields(typeof(Game), "hero", "hud", "curLevel", "user", "wasModalPause"); Fields(typeof(Level), "game", "entities", "scroller");
        Fields(typeof(HUD), "minimap"); Fields(typeof(dc.ui.hud.MiniMap), "isFullscreen"); Fields(typeof(dc.Entity), "_level", "destroyed");
        foreach (var type in new[] { typeof(ReplaceItem), typeof(ReplaceSingleItem), typeof(ReplaceItemWithDual) }) Fields(type, "controller", "source", "endCb");
        foreach (var type in new[] { typeof(PerkSelect), typeof(AspectSelect), typeof(ForgeLegendary), typeof(ForgeUnderground), typeof(CollectorPanel), typeof(RewardPopup), typeof(StatsPanel) }) Fields(type, "controller");
        Fields(typeof(dc.ui.pause.DefaultPause), "controller", "uponClosing", "showHUDonClose"); Fields(typeof(TierSelect), "controller", "sourceEnt", "hero"); Fields(typeof(GridSelector), "controller", "onClose");
        Fields(typeof(SkinSelector), "skinner"); Fields(typeof(BossRushStatueSelector), "architect");
        Fields(typeof(Confirmation), "controller", "from", "onValidate", "onCancel"); Fields(typeof(SpeedrunPopUp), "controller", "onEndDone");
        Fields(typeof(dc.en.inter.FlaskGoggles), "isActivated", "ui", "controller");
        Fields(typeof(TierSelect), "tiers", "curTierId"); Fields(typeof(TierInfo), "ii"); Fields(typeof(ItemDrop), "item"); Fields(typeof(InventItem), "posID"); Fields(typeof(Inventory), "items");
        Fields(typeof(Hero), "inventory", "curRally", "focused"); Fields(typeof(dc.Entity), "life", "oldLife", "maxLife", "bonusLife", "brutalityTier");
        Fields(typeof(dc.Main), "options"); Fields(typeof(dc.User), "mainGame");
        Prefix(typeof(dc.Options).GetMethod("save"), nameof(SaveOptions), own);
        Prefix(typeof(TierSelect).GetMethod("validate"), nameof(Validate), own);
        Prefix(typeof(Inventory).GetMethod("hasWeaponInBackpack"), nameof(HasBack), own);
        Prefix(typeof(Hero).GetMethod("applyItemPickEffect"), nameof(Pick), own);
        Prefix(typeof(Hero).GetMethod("computeTiers"), nameof(Tiers), own);
        Prefix(typeof(dc.Entity).GetMethod("destroy"), nameof(DestroyEntity), own);
        Prefix(typeof(dc.hl.types.ArrayObj).GetMethod("push"), nameof(PushItem), own);
        Prefix(typeof(dc.hl.types.ArrayObj).GetMethod("remove"), nameof(RemoveItem), own);
        Prefix(typeof(dc.libs.Process).GetMethod("disposeImmediately"), nameof(DisposeNow), own);
        Prefix(typeof(dc.libs.Process).GetMethod("destroy"), nameof(Destroy), own);
        Prefix(typeof(Game).GetMethod("resume"), nameof(Resume), own);
        Prefix(typeof(Hero).GetMethod("unlockControls"), nameof(UnlockHero), own);
        foreach (var type in new[] { typeof(GridSelector), typeof(SkinSelector), typeof(HeadSelector), typeof(BossRushStatueSelector) })
            Prefix(type.GetMethod("close", All | BindingFlags.DeclaredOnly), nameof(CloseShop), own);
        Prefix(typeof(dc.en.inter.FlaskGoggles).GetMethod("leaveGoggles"), nameof(LeaveGoggles), own);
        Prefix(typeof(dc.Main).GetMethod("launchGame"), nameof(Launch), own);
        Prefix(typeof(dc.Boot).GetMethod("returnToMainMenu"), nameof(ToTitle), own);
        Prefix(typeof(HaxeProxyBase).GetMethod("ToString", Type.EmptyTypes), nameof(Said), own);
        var mod = typeof(ModEntry).Assembly;
        Prefix(mod.GetType("TwinCells.Story.ManualStoryRuntime")!.GetMethod("Barrier", All), nameof(Yes), own);
        Prefix(mod.GetType("TwinCells.Story.ManualStoryRuntime")!.GetMethod("SaveAuthoritative", All), nameof(Skip));
        Prefix(typeof(GameDataSync).GetMethod("EnsureLocalSerializerForSave", All), nameof(Skip));
        Prefix(typeof(GhostHero).GetMethod("PurgeGhostKingsFromCurrentGame", All), nameof(Skip));
        Prefix(typeof(GameDataSync).GetMethod("SwapToOriginalUserData", All), nameof(Skip));
        Prefix(typeof(GameDataSync).GetMethod("SwapToLocalSerializerSync", All), nameof(Skip));
        Prefix(typeof(LobbySession).GetMethod("PrepareCurrentWorldForRestartTransition", All), nameof(Skip));
        Prefix(typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization).GetMethod("BeforeClientShaderLaunch", All), nameof(Skip));
        if (mod.GetType("TwinCells.UI.WorldWindows") is { } windows)
            foreach (var method in windows.GetMethods(All | BindingFlags.DeclaredOnly).Where(m => PatchProcessor.GetOriginalInstructions(m).Any(op => op.operand is MethodInfo { Name: "dispose" or "fullscreenMap" })))
                Hooks.Patch(method, transpiler: new HarmonyMethod(own.GetMethod(nameof(Redirected))));
    }
    public static bool Yes(ref bool __result) { __result = true; return false; }
    public static bool Said(object __instance, ref string __result) { if (__instance is not dc.String s) return true; __result = Words(s); return false; }

    public static int Run()
    {
        Install();
        WorldEnds(); Hammered(); OtherWindows(); Backpack(); Scrolls(); Seen(); Floors();
        Console.WriteLine($"world windows failures={failures}");
        return failures;
    }
}
