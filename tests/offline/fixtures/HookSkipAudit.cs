using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc;
using dc.cine;
using dc.cine.kf;
using dc.en;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using HaxeProxy.Runtime;
using Affect = Hashlink.Virtuals.virtual_a_t_uniqId_val_;
using Game = dc.pr.Game;
using ArrayObj = dc.hl.types.ArrayObj;
using Proc = dc.libs.Process;
using Type = System.Type;
using Math = System.Math;

// BETA1 AUDIT1. Drives the shipped hooks whose skipped or altered original call left the game in a
// frame loop, a stuck state or a crash. Only VM fields, native calls and unrelated mod effects are
// stand-ins; every decision under test runs in TwinCells.dll.
public static class HookSkipAudit
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly Assembly Mod = typeof(ModEntry).Assembly;
    static readonly Harmony Patches = new("tc.offline.hook.skip.audit");
    static readonly Dictionary<object, double> Time = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object, int> Kind = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object, double> Value = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<object, User?> MainUser = new(ReferenceEqualityComparer.Instance);
    static readonly List<string> Messages = new();
    static readonly List<(string Key, Action Action)> Queued = new();
    static readonly List<(object Target, bool? Immediate)> Tracks = new();
    static Game? gameMe, mainGame;
    static User? gameUser;
    static Main? mainMe;
    static dc.libs.Process? curProcess;
    static dc.pr.Level? heroLevel;
    static dc.Viewport? viewport;
    static bool storyFails, russian;
    static int exits, storageFailures, destroys, userSwaps, serializerSwaps, hostRestarts;
    static int checks, failures;

    static T Blank<T>() where T : class
    {
        var value = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(value);
        return value;
    }
    static Type Find(string name) => Mod.GetType(name, false) ?? Mod.GetTypes().Single(t => t.FullName == name || t.Name == name);
    static MethodInfo Method(Type type, string name) => type.GetMethod(name, Any) ?? throw new MissingMethodException(type.FullName, name);
    static void Set(Type type, object? owner, string name, object? value) =>
        (type.GetField(name, Any) ?? throw new MissingFieldException(type.FullName, name)).SetValue(owner, value);
    static void Check(string name, bool ok)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    }
    static void Prefix(MethodBase target, string prefix) =>
        Patches.Patch(target, prefix: new HarmonyMethod(typeof(HookSkipAudit).GetMethod(prefix, Any)));
    static void Getter(Type type, string property, string prefix) =>
        Prefix(type.GetProperty(property, Any)!.GetMethod!, prefix);
    static void Setter(Type type, string property, string prefix) =>
        Prefix(type.GetProperty(property, Any)!.SetMethod!, prefix);

    // VM fields and native calls.
    static bool AffectTime(object __instance, ref double __result) { __result = Time[__instance]; return false; }
    static bool AffectKind(object __instance, ref int __result) { __result = Kind.TryGetValue(__instance, out var a) ? a : 0; return false; }
    static bool AffectValue(object __instance, ref double __result) { __result = Value.TryGetValue(__instance, out var v) ? v : 0; return false; }
    static bool GameClass(ref dc.pr._Game __result) { __result = GameStatics; return false; }
    static readonly dc.pr._Game GameStatics = Blank<dc.pr._Game>();
    static bool GameMe(ref Game? __result) { __result = gameMe; return false; }
    static bool SetGameMe(Game? __0) { gameMe = __0; return false; }
    static bool GameUser(ref User? __result) { __result = gameUser; return false; }
    static bool UserMainGame(ref Game? __result) { __result = mainGame; return false; }
    static bool ReadMainUser(object __instance, ref User? __result) { MainUser.TryGetValue(__instance, out __result); return false; }
    static bool WriteMainUser(object __instance, User? __0) { MainUser[__instance] = __0; return false; }
    static bool NotDestroyed(ref bool __result) { __result = false; return false; }
    static bool HeroLevel(ref dc.pr.Level? __result) { __result = heroLevel; return false; }
    static bool LevelViewport(ref dc.Viewport? __result) { __result = viewport; return false; }
    static bool Tracked(object __instance, ref dc.Entity? __result)
    {
        __result = Tracks.Where(t => ReferenceEquals(__instance, viewport)).Select(t => t.Target).LastOrDefault() as dc.Entity;
        return false;
    }
    static bool Track(dc.Entity __0, bool? __1) { Tracks.Add((__0, __1)); return false; }
    static bool Destroy(Proc __instance)
    {
        destroys++;
        if (__instance is Game game) game.destroyed = true;
        return false;
    }
    static readonly List<Game> attached = new();
    static int detaches;
    static bool Child(int __0, ref object __result) { __result = attached[__0]; return false; }
    static bool Detach(ArrayObj __instance, object __0, ref bool __result)
    {
        detaches++;
        __result = ReferenceEquals(mainMe?.children, __instance) && attached.Remove((Game)__0);
        __instance.length = attached.Count;
        return false;
    }
    static bool MainClass(ref dc._Main __result) { __result = MainStatics; return false; }
    static readonly dc._Main MainStatics = Blank<dc._Main>();
    static bool MainMe(ref Main? __result) { __result = mainMe; return false; }
    static bool CurrentProcess(ref dc.libs.Process? __result) { __result = curProcess; return false; }
    static bool Russian(ref bool __result) { __result = russian; return false; }
    static bool Skip() => false;
    // Unrelated mod effects and the story store.
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool SlotOne(ref int __result) { __result = 1; return false; }
    static bool Cold() => storyFails ? throw new IOException("story slot is read-only") : false;
    static bool Message(string __0) { Messages.Add(__0); return false; }
    static bool UserSwap(ref bool __result) { userSwaps++; __result = true; return false; }
    static bool SerializerSwap(ref bool __result) { serializerSwaps++; __result = true; return false; }
    static bool Enqueue(string __0, Action __1) { Queued.Add((__0, __1)); return false; }
    static bool Exit() { exits++; return false; }
    static bool Storage() { storageFailures++; return false; }
    static bool ActiveRun(ref bool __result, ref int seed) { seed = 77; __result = true; return false; }
    static bool NoRestart(ref long __result) { hostRestarts++; __result = 0; return false; } // e.g. PairWorldOpen false

    static void Install()
    {
        Getter(typeof(Affect), "t", nameof(AffectTime));
        Getter(typeof(Affect), "a", nameof(AffectKind));
        Getter(typeof(Affect), "val", nameof(AffectValue));
        Getter(typeof(Game), "Class", nameof(GameClass));
        Getter(typeof(dc.pr._Game), "ME", nameof(GameMe));
        Setter(typeof(dc.pr._Game), "ME", nameof(SetGameMe));
        Getter(typeof(Game), "user", nameof(GameUser));
        Getter(typeof(User), "mainGame", nameof(UserMainGame));
        Getter(typeof(Main), "user", nameof(ReadMainUser));
        Setter(typeof(Main), "user", nameof(WriteMainUser));
        Getter(typeof(dc.Entity), "destroyed", nameof(NotDestroyed));
        Getter(typeof(dc.Entity), "_level", nameof(HeroLevel));
        Getter(typeof(dc.pr.Level), "viewport", nameof(LevelViewport));
        Getter(typeof(dc.Viewport), "tracked", nameof(Tracked));
        Prefix(Method(typeof(dc.Viewport), "track"), nameof(Track));
        Prefix(Method(typeof(dc.libs.Process), "destroy"), nameof(Destroy));
        MenuScene.Fields(typeof(Proc), "parent", "children", "paused", "destroyed", "onDisposeCb", "root", "delayer", "cd", "tw");
        MenuScene.Fields(typeof(Game), "curCine", "controller", "log", "hud");
        MenuScene.Fields(typeof(ArrayObj), "length");
        Prefix(Method(typeof(ArrayObj), "getDyn"), nameof(Child));
        Prefix(Method(typeof(ArrayObj), "remove"), nameof(Detach));
        Getter(typeof(Main), "Class", nameof(MainClass));
        Getter(typeof(dc._Main), "ME", nameof(MainMe));
        Getter(typeof(Main), "curProcess", nameof(CurrentProcess));
        Prefix(Method(Find("TwinCells.UI.GameLanguage"), "IsRussian"), nameof(Russian));
        Prefix(Method(typeof(dc.libs.Process), "disposeImmediately"), nameof(Skip));
        Prefix(Method(typeof(Hero), "cancelSkillControlLock"), nameof(Skip));
        Prefix(Method(typeof(Hero), "unlockControls"), nameof(Skip));
        Prefix(Method(typeof(ModEntry), "EnsureHeroVisibilityAfterRoomChange"), nameof(Skip));
        var session = Find("DeadCellsMultiplayerMod.LobbySession");
        Prefix(Method(session, "ShouldUseMultiplayerSaveStore"), nameof(Yes));
        Prefix(Method(session, "ResolveSaveSlotNumber"), nameof(SlotOne));
        Prefix(Method(session, "ForceExitToMainMenu"), nameof(Exit));
        Prefix(Method(session, "StorageFailure"), nameof(Storage));
        Prefix(Method(typeof(NetNode), "BeginHostRestart"), nameof(NoRestart));
        Prefix(Method(Find("DeadCellsMultiplayerMod.RunLaunchCoordinator"), "TryGetActiveRunSeedForNativeRestart"), nameof(ActiveRun));
        Prefix(Method(Find("TwinCells.Pairs.PairStore"), "FinishLoad"), nameof(Skip));
        Prefix(Method(Find("TwinCells.Story.ManualStoryRuntime"), "Cold"), nameof(Cold));
        Prefix(Method(Find("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI"), "PushSystemMessage"), nameof(Message));
        var sync = Find("GameDataSync");
        Prefix(Method(sync, "SwapToOriginalUserData"), nameof(UserSwap));
        Prefix(Method(sync, "SwapToLocalSerializerSync"), nameof(SerializerSwap));
        Prefix(Method(Find("DeadCellsMultiplayerMod.MainThreadPump"), "EnqueueCriticalMainThreadCoalesced"), nameof(Enqueue));
    }

    static ModEntry Entry(NetRole role, bool downed, Hero? hero)
    {
        var entry = Blank<ModEntry>();
        Set(typeof(ModEntry), entry, "_netRole", role);
        Set(typeof(ModEntry), entry, "_localFakeDead", downed);
        typeof(ModEntry).GetProperty("Instance", Any)!.SetValue(null, entry);
        ModEntry.me = hero!;
        if (role == NetRole.None) { ModEntry._net = null; return entry; }
        var net = Blank<NetNode>();
        Set(typeof(NetNode), net, "_useSteamTransport", true); // IsAlive without a socket or SDK
        Set(typeof(NetNode), net, "_cts", new CancellationTokenSource());
        Set(typeof(NetNode), net, "_role", role);
        ModEntry._net = net;
        return entry;
    }

    public static void Run()
    {
        Install();
        ShieldLoop();
        QuitAgain();
        Dispose();
        EndedLaunch();
        RefusedPairLoad();
        NewGameSkip();
        ThroneCamera();
        RichterHostDeath();
        Console.WriteLine($"hook skip audit {checks - failures}/{checks}");
        if (failures != 0) throw new Exception("hook skip regression");
    }

    // KW-REMOVEAFFECTS and its applyAttackResult caller. f@852 ops 56-129 (Entity.hx:1436-1447):
    // while (affects[125].length > 0 && dmg > 0) { e = getShortestAffect(125); used = min(max(e.val, 0), dmg);
    // dmg -= used; e.val -= used; if (0 >= e.val) removeAffects(e); }  Only the removal shortens the list.
    static void ShieldLoop()
    {
        var hooks = Find("DeadCellsMultiplayerMod.Ghost.KingWeaponHooks");
        var depth = Find("DeadCellsMultiplayerMod.Ghost.KingWeaponSupport").GetField("_contextDepth", Any)!;
        var remove = Method(hooks, "Hook_Entity_removeAffects").CreateDelegate<Action<Hook_Entity.orig_removeAffects, Entity, Affect>>();
        var hero = Blank<Hero>();
        foreach (var (name, downed, context) in new[] { ("downed", true, 0), ("King", false, 1), ("downed King", true, 1) })
        {
            Entry(NetRole.Client, downed, hero);
            depth.SetValue(null, context);
            var first = Blank<Affect>();
            var second = Blank<Affect>();
            Kind[first] = Kind[second] = 125;
            Value[first] = 4; Value[second] = 3;
            Time[first] = 2; Time[second] = 5;
            var shields = new List<Affect> { first, second };
            double dmg = 10;
            int visits = 0, removed = 0;
            while (shields.Count > 0 && dmg > 0 && visits < 16)
            {
                visits++;
                var e = shields.OrderBy(a => Time[a]).First();
                var used = Math.Ceiling(Math.Min(Math.Max(Value[e], 0), dmg));
                dmg -= used;
                Value[e] -= used;
                if (0 >= Value[e])
                    remove((self, arg) => { if (ReferenceEquals(self, hero) && shields.Remove(arg)) removed++; }, hero, e);
            }
            Check($"{name} shield hit visits={visits} removed={removed} dmg={dmg} left={shields.Count}",
                visits == 2 && removed == 2 && dmg == 3 && shields.Count == 0);

            var big = Blank<Affect>();
            Kind[big] = 125; Value[big] = 20; Time[big] = 4;
            shields = new List<Affect> { big };
            dmg = 5; visits = 0; removed = 0;
            while (shields.Count > 0 && dmg > 0 && visits < 16)
            {
                visits++;
                var e = shields[0];
                var used = Math.Ceiling(Math.Min(Math.Max(Value[e], 0), dmg));
                dmg -= used;
                Value[e] -= used;
                if (0 >= Value[e])
                    remove((self, arg) => { if (shields.Remove(arg)) removed++; }, hero, e);
            }
            Check($"{name} shield absorbs visits={visits} left={shields.Count} val={Value[big]}",
                visits == 1 && removed == 0 && shields.Count == 1 && Value[big] == 15);
        }

        void Single(string name, Entity self, bool downed, int context, int kind, double val, double time, int expected)
        {
            Entry(NetRole.Client, downed, hero);
            depth.SetValue(null, context);
            var item = Blank<Affect>();
            Kind[item] = kind; Value[item] = val; Time[item] = time;
            int calls = 0;
            remove((e, a) => { if (ReferenceEquals(e, self) && ReferenceEquals(a, item)) calls++; }, self, item);
            Check($"{name} orig={calls}", calls == expected);
        }
        Single("downed live shield", hero, true, 0, 125, 5, 3, 0);
        Single("King live shield", hero, false, 1, 125, 5, 3, 0);
        Single("downed spent other affect", hero, true, 0, 7, 0, 3, 0);
        Single("downed expired other affect", hero, true, 0, 7, 0, 0, 1);
        Single("King expired other affect", hero, false, 1, 7, 0, 0, 0);
        Single("standing spent shield", hero, false, 0, 125, 0, 3, 1);
        Single("mob spent shield while downed", Blank<Mob>(), true, 0, 125, 0, 3, 1);
        depth.SetValue(null, 0);
    }

    // MSR-MAIN-ONEXIT. Boot.onExit (f@6132) closes the window only when Main.onExit is true, and a refused
    // quit arms no retry. A second quit soon after a refusal must close; each refusal must say why.
    // Main.onExit (f@5641 ops 13-37) defers to a live cinematic: waitToExit=2 and false. Main.update (f@5656
    // ops 6-16) then calls $Boot.exit -> Boot.onExit -> Main.onExit again two frames later.
    static void QuitAgain()
    {
        const string Hint = "Quit again within 10 s to close without the story save";
        const string HintRu = "Выйдите ещё раз в течение 10 с, чтобы закрыть игру без сохранения сюжета";
        const string Reason = "Story progress is not saved yet. See the log for details.";
        const string ReasonRu = "Сюжетный прогресс ещё не сохранён. Подробности в журнале.";
        var runtime = Find("TwinCells.Story.ManualStoryRuntime");
        var onExit = Method(runtime, "OnExit").CreateDelegate<Func<Hook_Main.orig_onExit, Main, bool>>();
        var failuresField = runtime.GetField("saveFailures", Any)!;
        var refusedField = runtime.GetField("refusedExit", Any);
        var main = Blank<Main>();
        Entry(NetRole.Host, false, Blank<Hero>());
        void Quit(string name, bool fails, bool native, bool expected, int expectedOrig, int pending = -1, bool bump = false)
        {
            storyFails = fails;
            Messages.Clear();
            int calls = 0;
            bool result = onExit(m => { calls++; if (bump) failuresField.SetValue(null, (long)failuresField.GetValue(null)! + 1); return native; }, main);
            int shown = Messages.Count(m => m == (russian ? ReasonRu : Reason));
            // Only the mod's own refusal (story barrier or failed story save) asks for the second quit.
            int hints = Messages.Count(m => m == (russian ? HintRu : Hint));
            bool modRefused = !expected && (expectedOrig == 0 || bump);
            Check($"{name} result={result} orig={calls} pending={shown} hints={hints} messages=[{string.Join(" | ", Messages)}]",
                result == expected && calls == expectedOrig && (pending < 0 || shown == pending) &&
                hints == (modRefused ? 1 : 0) && Messages.Count == shown + hints);
        }
        Quit("first quit refused", true, true, false, 0, 1);
        refusedField?.SetValue(null, Environment.TickCount64 - 10_001); // the ten seconds ran out
        Quit("expired escape is refused again", true, true, false, 0, 1);
        Quit("second quit closes", true, true, true, 1);
        Quit("later quit refused again with reason", true, true, false, 0, 1);
        Quit("quit again closes", true, true, true, 1);
        Quit("native refusal", false, false, false, 1);
        Quit("native refusal arms no escape", true, true, false, 0, 1);
        Quit("escape after story refusal", true, true, true, 1);
        Quit("healthy quit", false, true, true, 1, 0);
        Quit("failed story save refuses", false, true, false, 1, -1, true);
        Quit("quit after failed story save closes", false, true, true, 1);
        Quit("refused before a cinematic", true, true, false, 0, 1);
        Quit("second quit deferred by the cinematic", true, false, false, 1, 0);
        Quit("Main.update retry closes", true, true, true, 1, 0);
        russian = true;
        Quit("Russian refusal", true, true, false, 0, 1);
        Quit("Russian second quit closes", true, true, true, 1);
        russian = false;
        storyFails = false;
    }

    // ME-GAME-ONDISPOSE. libs.Process._dispose (f@623) calls onDispose once and never revisits it.
    static void Dispose()
    {
        var entry = Entry(NetRole.Client, false, Blank<Hero>());
        var hook = Method(typeof(ModEntry), "Hook_Game_onDispose").CreateDelegate<Action<dc.pr.Hook_Game.orig_onDispose, Game>>(entry);
        var game = Blank<Game>();
        gameUser = Blank<User>();
        foreach (var fails in new[] { true, false })
        {
            storyFails = fails;
            userSwaps = serializerSwaps = 0;
            int calls = 0;
            hook(g => { if (ReferenceEquals(g, game)) calls++; }, game);
            Check($"client dispose story-fails={fails} orig={calls} userSwap={userSwaps} serializerSwap={serializerSwaps}",
                calls == 1 && userSwaps == 1 && serializerSwaps == 1);
        }
        storyFails = false;
        gameUser = null;
    }

    // RW-MAIN-LAUNCHGAME. Credits (#10402), EnterTimeKeeperRoomFirst (#12738), HomunculusFountainExit (#14333) and
    // LighthousePipeExit (#14640) run User.endMainGame and writeSave, then one launchGame that nothing retries.
    static void EndedLaunch()
    {
        var session = Find("DeadCellsMultiplayerMod.LobbySession");
        var launch = Method(session, "OnMainLaunchGame")
            .CreateDelegate<Action<Hook_Main.orig_launchGame, Main, LaunchMode, bool?, double?>>();
        var main = Blank<Main>();
        MainUser[main] = Blank<User>();
        Entry(NetRole.Host, false, Blank<Hero>());
        storyFails = true;
        void Launch(string name, Game? live, Game? running, int expectedExits)
        {
            gameMe = live; mainGame = running;
            Queued.Clear(); exits = 0;
            int calls = 0;
            launch((m, mode, fast, duration) => calls++, main, Blank<LaunchMode.NewGame>(), null, null);
            var keys = string.Join(",", Queued.Select(q => q.Key));
            foreach (var (_, action) in Queued.ToArray()) action();
            Check($"{name} orig={calls} queued=[{keys}] exits={exits}", calls == 0 && exits == expectedExits);
        }
        var world = Blank<Game>();
        Launch("ended run with failed story barrier leaves for the title", world, null, 1);
        Launch("menu launch from a live run stays refused", world, world, 0);
        Launch("title launch stays refused", null, null, 0);
        storyFails = false;
        gameMe = mainGame = null;
    }

    // PNIO-MAIN-GETGAME. Main.transition's closure (#8398) hides the loading screen only for a non-null game.
    // The pr.Game constructor (f@5461 op201) runs libs.Process (f@624), which calls init (Game.ME, Game.hx:318)
    // and adds the Game to Main; Main.transition adopts only a returned Game.
    static void RefusedPairLoad()
    {
        var io = Find("TwinCells.Pairs.PairNativeIO");
        var hook = Method(io, "GameHook").CreateDelegate<Func<Hook_Main.orig_getGame, Main, LaunchMode, Game>>();
        var mode = Find("TwinCells.Pairs.PairMode");
        var pair = Find("TwinCells.Pairs.PairSession");
        var store = Find("TwinCells.Pairs.PairStore");
        var main = Blank<Main>();
        var title = Blank<User>();
        object Session(bool refused, bool profile)
        {
            var s = RuntimeHelpers.GetUninitializedObject(pair);
            GC.SuppressFinalize(s);
            Set(pair, s, "gate", new object());
            Set(pair, s, "NativeLoadFailed", refused);
            Set(pair, s, "profileLaunch", profile);
            var files = RuntimeHelpers.GetUninitializedObject(store);
            GC.SuppressFinalize(files);
            Set(pair, s, "Store", files);
            return s;
        }
        void Load(string name, object? session, Func<Game?> native, int expectedOrig, int expectedRetired, int expectedExits,
            dc.libs.Process? rebuilt = null, Game? prior = null)
        {
            Set(mode, null, "requested", true);
            Set(mode, null, "current", session);
            MainUser[main] = title;
            mainMe = main; curProcess = null; gameMe = prior;
            Queued.Clear(); exits = storageFailures = destroys = detaches = 0;
            attached.Clear();
            main.children = MenuScene.New<ArrayObj>();
            int calls = 0, updates = 0;
            Game? built = null;
            var game = hook((m, launchMode) => {
                calls++;
                if (native() is not { } child) return null!;
                built = gameMe = child;
                child.parent = main;
                attached.Add(child);
                main.children.length = attached.Count;
                return child;
            }, main, Blank<LaunchMode.NewGame>());
            // #620 skips dead children. #622 sweeps those marked by destroy().
            void Frame()
            {
                foreach (var child in attached.ToArray())
                {
                    if (!child.destroyed)
                    {
                        if (!child.paused) updates++;
                        continue;
                    }
                    if (destroys != 1 || detaches != 0) continue; // a failed detach cannot count as destroy()
                    attached.Remove(child);
                    main.children.length = attached.Count;
                    child.parent = null!;
                    if (ReferenceEquals(gameMe,child)) gameMe = null;
                }
            }
            Frame();
            var keys = string.Join(",", Queued.Select(q => q.Key));
            curProcess = rebuilt;
            foreach (var (_, action) in Queued.ToArray()) action();
            Frame();
            Check($"{name} game={(game == null ? "null" : "live")} orig={calls} destroyed={destroys} detached={detaches} updates={updates} storage={storageFailures} queued=[{keys}] exits={exits}",
                game == null && calls == expectedOrig && destroys + detaches == expectedRetired && storageFailures == 1 &&
                (expectedRetired == 0 ? built == null : built is { destroyed:true, parent:null }) &&
                attached.Count == 0 && main.children.length == 0 && updates == 0 &&
                ReferenceEquals(gameMe, prior) && prior?.destroyed != true && keys == "pair:failed-load" &&
                exits == expectedExits && ReferenceEquals(MainUser[main], title));
        }
        try
        {
            // PartnerLoadRefused during the launch window.
            Load("refused pair load", Session(true, false), () => Blank<Game>(), 0, 0, 1);
            // Hero.init or readSave refuses inside orig (LoadFailed); GetGame's check then throws on the built Game.
            var inside = Session(false, true);
            Load("load refused inside orig destroys its built game", inside,
                () => { Set(pair, inside, "NativeLoadFailed", true); return MenuScene.New<Game>(); }, 1, 1, 1);
            var fallback = Session(false, true);
            Load("load refused inside orig keeps the fallback title", fallback,
                () => { Set(pair, fallback, "NativeLoadFailed", true); return MenuScene.New<Game>(); }, 1, 1, 0, Blank<dc.pr.TitleScreen>());
            var early = Session(false, true);
            Load("load refused before the Game keeps the earlier one", early,
                () => { Set(pair, early, "NativeLoadFailed", true); return null; }, 1, 0, 1, null, MenuScene.New<Game>());
            // The session was released during the transition: PairMode.Current throws and no owner is left.
            Load("released session leaves the stranded loader", null, () => Blank<Game>(), 0, 0, 1);
            Load("FIX1.2 released session leaves a live Game", null, () => Blank<Game>(), 0, 0, 1, Blank<Game>());
            Load("released session keeps a rebuilt title", null, () => Blank<Game>(), 0, 0, 0, Blank<dc.pr.TitleScreen>());
        }
        finally
        {
            Set(mode, null, "current", null);
            Set(mode, null, "requested", false);
            mainMe = null; curProcess = null; gameMe = null;
        }
    }

    // GDS-USER-NEWGAME. Only Main.initGame (f@5646 op153) calls User.newGame (f@245), and only Main.getGame
    // (f@5644 op62) calls initGame, inside a Main.transition factory. A skipped orig leaves Main.curProcess null
    // under the loading screen (#8398 ops 14-18). A pending restart fails through ExitRestart and a PAIR launch
    // through PairNativeIO.GameHook; nothing else retries.
    static void NewGameSkip()
    {
        var newGame = Method(Find("GameDataSync"), "user_hook_new_game");
        var mode = Find("TwinCells.Pairs.PairMode");
        var session = Find("DeadCellsMultiplayerMod.LobbySession");
        var departing = typeof(NetNode).GetField("ManualRestartDepartingWorld", Any)!;
        var failure = typeof(NetNode).GetField("HostRestartFailure", Any)!;
        var main = Blank<Main>();
        void Launch(string name, bool fails, NetNode? net, bool pair, int expectedExits, bool cleared)
        {
            storyFails = fails;
            Set(session, null, "<NetRef>k__BackingField", net); // the setter retires the previous node
            Set(mode, null, "requested", pair);
            mainMe = main; curProcess = null;
            Queued.Clear(); exits = 0; hostRestarts = 0;
            int calls = 0;
            Hook_User.orig_newGame orig = (self, lvl, twitch, custom, customMode, launch) => calls++;
            newGame.Invoke(null, new object?[] { orig, Blank<User>(), 47, null, false, false, Blank<LaunchMode.NewGame>() });
            var keys = string.Join(",", Queued.Select(q => q.Key));
            foreach (var (_, action) in Queued.ToArray()) action();
            var left = net == null ? null : departing.GetValue(net);
            Check($"{name} orig={calls} hostRestarts={hostRestarts} queued=[{keys}] exits={exits} departing={(left == null ? "none" : "kept")}",
                calls == 0 && exits == expectedExits && (net == null || (left == null) == cleared));
        }
        try
        {
            Entry(NetRole.None, false, Blank<Hero>());
            Launch("story fault at newGame leaves for the title", true, null, false, 1, true);
            Entry(NetRole.Host, false, Blank<Hero>());
            var host = ModEntry._net!;
            Set(typeof(NetNode), host, "RestartSync", new object());
            departing.SetValue(host, Blank<Game>()); // pause Restart, LaunchAfterPairCheckpoint
            Launch("story fault after a pause Restart leaves for the title", true, host, false, 1, true);
            departing.SetValue(host, Blank<Game>());
            Launch("unclaimed host restart leaves for the title", false, host, false, 1, true);
            departing.SetValue(host, Blank<Game>());
            Launch("PAIR host restart leaves through GetGame", false, host, true, 0, true);
            departing.SetValue(host, Blank<Game>());
            Set(typeof(NetNode), host, "_restartPending", 1);
            Launch("story fault in a pending restart is left to ExitRestart", true, host, false, 0, false);
            Launch("overlapping host restart is left to ExitRestart", false, host, false, 0, false);
            var reason = failure.GetValue(host) as string;
            Check($"overlapping restart failure={reason}", reason == "overlapping-native-launch");
        }
        finally
        {
            Set(mode, null, "requested", false);
            Set(session, null, "<NetRef>k__BackingField", null);
            storyFails = false; mainMe = null;
            ModEntry._net = null;
        }
    }

    // BC-KILLKINGCINEM-CTOR. Throne.onActivate (f@9711) stops the viewport (Throne.hx:136) before this
    // constructor; only the cine's tween closure (#24769) moves on.
    static void ThroneCamera()
    {
        foreach (var role in new[] { NetRole.Client, NetRole.Host })
        {
            var hero = Blank<Hero>();
            var entry = Entry(role, false, hero);
            var hook = Method(typeof(ModEntry), "Hook__KillKingCinem__constructor__")
                .CreateDelegate<Action<Hook__KillKingCinem.orig___constructor__, KillKingCinem, HlAction>>(entry);
            heroLevel = Blank<dc.pr.Level>();
            viewport = Blank<dc.Viewport>();
            Tracks.Clear(); destroys = 0;
            int calls = 0;
            hook((e, tween) => calls++, Blank<KillKingCinem>(), null!); // the tween closure is only forwarded
            bool tracked = Tracks.Count == 1 && ReferenceEquals(Tracks[0].Target, hero) && Tracks[0].Immediate == true;
            Check($"{role} throne activation orig={calls} cineDestroyed={destroys} heroTracked={tracked}",
                role == NetRole.Client ? calls == 0 && destroys == 1 && tracked : calls == 1 && Tracks.Count == 0);
        }
        heroLevel = null; viewport = null;
    }

    // FD-CINE-HERODEATHBASE through RichterDeath. Richter.onDie (f@8085) -> startDeathCine (f@8086) ->
    // new RichterDeath (f@15250), whose op1 calls the HeroDeathBase constructor and then uses its fields.
    static void RichterHostDeath()
    {
        void Death(string name, NetRole role, bool lostOwnHero, int expectedOrig)
        {
            var hero = Blank<Hero>();
            var entry = Entry(role, role != NetRole.None, hero);
            var richter = Method(typeof(ModEntry), "Hook__RichterDeath__constructor__")
                .CreateDelegate<Action<Hook__RichterDeath.orig___constructor__, RichterDeath, Hero, bool>>(entry);
            var baseHook = Method(typeof(ModEntry), "Hook__HeroDeathBase__constructor__")
                .CreateDelegate<Action<Hook__HeroDeathBase.orig___constructor__, HeroDeathBase, Hero, bool>>(entry);
            var built = new HashSet<object>(ReferenceEqualityComparer.Instance);
            int calls = 0;
            string error = "none";
            destroys = 0;
            var cine = Blank<RichterDeath>();
            try
            {
                richter((e, body, lib) =>
                {
                    calls++;
                    baseHook((b, h, mob) => built.Add(b), e, body, false); // RichterDeath.hx:14
                    if (!built.Contains(e)) throw new NullReferenceException("RichterDeath op45: hero of a half-built cine");
                }, cine, lostOwnHero ? hero : Blank<Hero>(), false);
            }
            catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
            Check($"{name} orig={calls} built={built.Count} error={error}",
                error == "none" && calls == expectedOrig && built.Count == expectedOrig);
        }
        Death("host Richter co-op death", NetRole.Host, true, 0);
        Death("host Richter remote body", NetRole.Host, false, 1);
        Death("guest Richter death", NetRole.Client, true, 0);
        Death("Richter death without a session", NetRole.None, true, 1);
    }
}
