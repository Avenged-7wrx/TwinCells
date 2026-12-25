using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using dc;
using dc.cine;
using dc.cine.coll;
using dc.cine.kf;
using dc.en;
using dc.en.inter;
using DeadCellsMultiplayerMod;
using HarmonyLib;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ArrayObj = dc.hl.types.ArrayObj;
using Game = dc.pr.Game;
using Level = dc.pr.Level;
using LevelMap = dc.level.LevelMap;
using Script = dc.libs.misc.Cinematic;
using Type = System.Type;

// NET13 STORYA. Boss intros, story scenes and endings in the shipped DLL. Game objects are memory stand-ins and the
// native bodies below repeat the v35 bytecode they name. Every decision under test runs in TwinCells.dll.
public static class StoryScenes
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const string RunEndEn = "Only the host can end this run. Wait for the host.";
    const string RunEndRu = "Завершить этот забег может только хост. Дождитесь его.";
    const string EndingEn = "The host is watching a story scene that ends this run. You will go on together.";
    const string EndingRu = "Хост смотрит сюжетную сцену, которая завершает этот забег. Дальше вы пойдёте вместе.";
    const string StoryEndEn = "The host is watching the last scene of the story. After it you both return to the menu.";
    const string StoryEndRu = "Хост смотрит последнюю сцену истории. После неё вы оба вернётесь в меню.";
    const string IntroEn = "The host is still in the boss scene. The fight starts when it ends.";
    const string IntroRu = "Хост ещё смотрит сцену с боссом. Бой начнётся, когда она закончится.";
    static readonly Assembly Mod = typeof(ModEntry).Assembly;
    static readonly Harmony Patches = new("tc.offline.story.scenes");
    static readonly ConditionalWeakTable<object, Dictionary<string, object?>> Memory = new();
    static readonly List<string> Messages = new();
    static readonly List<string> Sent = new();
    static readonly List<string> Trips = new(); // how the local player leaves for the Clock Room
    static readonly _LevelTransition Transitions = Blank<_LevelTransition>();
    static readonly Game World = Blank<Game>();
    static readonly dc.pr._Game GameStatics = Blank<dc.pr._Game>();
    static readonly Main MainMe = Blank<Main>();
    static List<string>? inbox;
    static NativeScene? scene;
    static bool russian, inRun, clockFails, popupOpen;
    // pr.Game.hasCinematic (f@664): a scene that is not over, or a popup.
    static bool CinematicOrPopup(ref bool __result) { __result = popupOpen || World.curCine is { destroyed: false }; return false; }
    static int teardowns, checks, failures;

    static T Blank<T>() where T : class
    {
        var value = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(value);
        return value;
    }
    static Type Find(string name) => Mod.GetType(name, false) ?? Mod.GetTypes().Single(t => t.FullName == name || t.Name == name);
    static MethodInfo Method(Type type, string name) => type.GetMethod(name, Any) ?? throw new MissingMethodException(type.FullName, name);
    static FieldInfo Field(Type type, string name) => type.GetField(name, Any) ?? throw new MissingFieldException(type.FullName, name);
    static void Check(string name, bool ok)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    }

    // ---- proxy fields ----
    public static T Get<T>(object target, string key) => Memory.GetOrCreateValue(target).TryGetValue(key, out var v) && v != null ? (T)v : default!;
    public static void Set<T>(object target, T value, string key) => Memory.GetOrCreateValue(target)[key] = value;
    public static IEnumerable<CodeInstruction> Body(MethodBase __originalMethod)
    {
        var m = (MethodInfo)__originalMethod;
        bool get = m.Name.StartsWith("get_", StringComparison.Ordinal);
        yield return new(OpCodes.Ldarg_0);
        if (!get) yield return new(OpCodes.Ldarg_1);
        yield return new(OpCodes.Ldstr, m.Name[4..]);
        yield return new(OpCodes.Call, typeof(StoryScenes).GetMethod(get ? nameof(Get) : nameof(Set))!
            .MakeGenericMethod(get ? m.ReturnType : m.GetParameters()[0].ParameterType));
        yield return new(OpCodes.Ret);
    }
    static void Fields(Type type, params string[] names)
    {
        foreach (var name in names)
            foreach (var accessor in (type.GetProperty(name, Any) ?? throw new MissingMemberException(type.FullName, name)).GetAccessors(true))
                Patches.Patch(AccessTools.GetDeclaredMember(accessor), transpiler: new HarmonyMethod(typeof(StoryScenes), nameof(Body)));
    }
    static void Prefix(MethodBase target, string prefix) =>
        Patches.Patch(AccessTools.GetDeclaredMember(target), prefix: new HarmonyMethod(typeof(StoryScenes).GetMethod(prefix, Any)));
    static dc.String Text(string value) { var s = Blank<dc.String>(); Set(s, value, "text"); return s; }

    // ---- prefixes ----
    static bool MakeText(string __0, ref dc.String __result) { __result = Text(__0); return false; }
    static bool ShowText(object __instance, ref string __result) { __result = Get<string>(__instance, "text"); return false; }
    static bool Skip() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool No(ref bool __result) { __result = false; return false; }
    static bool Russian(ref bool __result) { __result = russian; return false; }
    static bool InRun(ref bool __result) { __result = inRun; return false; }
    static bool Message(string __0) { Messages.Add(__0); return false; }
    static bool SendCine(string __0) { Sent.Add(__0); return false; }
    static bool Consume(ref List<string> levelIds, ref bool __result)
    {
        levelIds = inbox ?? new List<string>();
        inbox = null;
        __result = levelIds.Count > 0;
        return false;
    }
    static bool GameClass(ref dc.pr._Game __result) { __result = GameStatics; return false; }
    static bool GameMe(ref Game? __result) { __result = World; return false; }
    static bool Destroy(object __instance)
    {
        if (__instance is not GameCinematic cine) return false;
        teardowns++;
        cine.destroyed = true;
        return false;
    }

    // haxe.ds.StringMap
    static Dictionary<string, object> Map(object map)
    {
        var values = Get<Dictionary<string, object>>(map, "values");
        if (values == null) Set(map, values = new(), "values");
        return values;
    }
    static bool MapExists(object __instance, dc.String __0, ref bool __result) { __result = Map(__instance).ContainsKey(__0.ToString()); return false; }
    static bool MapGet(object __instance, dc.String __0, ref object? __result) { Map(__instance).TryGetValue(__0.ToString(), out __result); return false; }
    static bool MapSet(object __instance, dc.String __0, object __1) { Map(__instance)[__0.ToString()] = __1; return false; }
    static bool MapRemove(object __instance, dc.String __0, ref bool __result) { __result = Map(__instance).Remove(__0.ToString()); return false; }
    static nint Address(object value) => RuntimeHelpers.GetHashCode(value);
    static bool Pointer(object __instance, ref nint __result) { __result = Address(__instance); return false; }
    static bool Outfit(object __instance, dc.String __0, ref bool __result) { __result = Get<string>(__instance, "outfit") == __0.ToString(); return false; }
    // StoryManager.getNpcProgress and setNpcProgress (f@5603, f@5605). Only the Tick Priest is asked for.
    static bool PriestGet(object __instance, ref int? __result) { __result = Get<int>(__instance, "priest"); return false; }
    static bool PriestSet(object __instance, int __1) { Set(__instance, __1, "priest"); return false; }
    static bool Made(object __instance) { GC.SuppressFinalize(__instance); return false; }
    // GotoClockTower (f@13808) takes the hero along. Its onDispose (f@13809) calls gotoNoLoading("TopClockTower").
    static bool ClockScene(object __instance, Hero __0)
    {
        GC.SuppressFinalize(__instance);
        if (clockFails) throw new InvalidOperationException("glitch scene");
        Trips.Add(ReferenceEquals(__0, ModEntry.me) ? "scene" : "scene with a wrong hero");
        World.curCine = (GameCinematic)__instance;
        return false;
    }
    static bool TransitionClass(ref _LevelTransition __result) { __result = Transitions; return false; }
    static bool DownedPenalty() { Trips.Add("penalty"); return false; }
    static bool Unlocked(object __instance, dc.String __0, ref bool __result)
    {
        __result = Get<bool>(__instance, "unlocked:" + __0);
        return false;
    }

    // hl.types.ArrayObj over a managed list
    static ArrayObj Array(System.Collections.IList items) { var a = Blank<ArrayObj>(); Set(a, items, "items"); return a; }
    static bool ArrayLength(object __instance, ref int __result) { __result = Get<System.Collections.IList>(__instance, "items")?.Count ?? 0; return false; }
    static bool ArrayGet(object __instance, int __0, ref object? __result) { __result = Get<System.Collections.IList>(__instance, "items")[__0]; return false; }

    // ---- GameCinematic and its queue ----
    // libs.misc.Cinematic.update (f@2426): the first step loses time every update. It runs and leaves the queue when its
    // time is over and it waits for no signal. signal (f@2419) also releases a step that waits for "".
    // GameCinematic.update (f@4392 ops 21-25, 1276-1279): the player's button sends "next" while Game has a controller.
    sealed class NativeScene
    {
        internal readonly GameCinematic Cine;
        internal readonly System.Collections.ArrayList Steps = new();
        internal readonly bool HasSkip;
        internal bool Ready, SkipThrows, StepsThrow, Frozen;
        internal double ReadSeconds = 8, LineShown;
        internal double Seconds;
        internal NativeScene(GameCinematic cine, bool hasSkip)
        {
            Cine = cine; HasSkip = hasSkip;
            var script = Blank<Script>();
            Set(script, Array(new System.Collections.ArrayList { Array(Steps) }), "queues");
            Set(cine, script, "cm");
        }
        internal NativeScene Wait(double seconds) { Add(seconds, null); return this; }
        internal NativeScene Signal(string name) { Add(0, name); return this; }
        void Add(double seconds, string? signal)
        {
            var step = Blank<virtual_f_s_t_>();
            step.t = seconds;
            if (signal != null) step.s = Text(signal);
            Steps.Add(step);
        }
        // The last steps: unlockAi, setReady, destroyed = true.
        internal void Finish() { Steps.Clear(); Ready = true; Cine.destroyed = true; }
        internal void Update(double dt)
        {
            if (Cine.destroyed || Frozen) return;
            Seconds += dt;
            while (Steps.Count > 0)
            {
                var step = (virtual_f_s_t_)Steps[0]!;
                step.t -= dt;
                dt = 0;
                if (step.t > 0) return;
                var signal = step.s?.ToString();
                if (signal is "" or "next")
                {
                    LineShown = -step.t;
                    if (LineShown < ReadSeconds || World.controller == null) return;
                }
                else if (signal != null) return; // a named signal nobody sends
                Steps.RemoveAt(0);
            }
            Finish();
        }
    }
    // GameCinematic.onExit (f@4393): onSkip and destroyed = true, or false without a skip.
    static bool NativeSkip(GameCinematic __instance, ref bool __result)
    {
        if (scene is not { } s || !ReferenceEquals(s.Cine, __instance)) { __result = false; return false; }
        if (s.Cine.destroyed) { __result = true; return false; }
        if (!s.HasSkip) { __result = false; return false; }
        if (s.SkipThrows) throw new InvalidOperationException("skip callback");
        s.Finish();
        __result = true;
        return false;
    }
    // libs.misc.Cinematic.skip (f@2425): turbo, then update until no step is left.
    static bool BossIsReady(ref bool __result) { __result = scene?.Ready == true; return false; }
    static bool BossSetReady() { if (scene != null) scene.Ready = true; return false; }
    static bool TurboSteps()
    {
        if (scene is not { } s) return false;
        if (s.StepsThrow) throw new InvalidOperationException("step");
        s.Finish();
        return false;
    }

    static void Install()
    {
        Prefix(Method(typeof(HaxeProxyBase), "ToString"), nameof(ShowText));
        Prefix(Method(typeof(ModCore.Utilities.StringUtils), "AsHaxeString"), nameof(MakeText));
        Prefix(typeof(Game).GetProperty("Class", Any)!.GetMethod!, nameof(GameClass));
        Prefix(typeof(dc.pr._Game).GetProperty("ME", Any)!.GetMethod!, nameof(GameMe));
        Fields(typeof(Game), "curCine", "user", "hero", "controller");
        Prefix(Method(typeof(Game), "hasCinematic"), nameof(CinematicOrPopup));
        Fields(typeof(dc.libs.Process), "destroyed", "paused");
        Fields(typeof(GameCinematic), "cm");
        Fields(typeof(Script), "queues");
        Fields(typeof(virtual_f_s_t_), "s", "t");
        Prefix(typeof(dc.hl.types.ArrayBase).GetProperty("length", Any)!.GetMethod!, nameof(ArrayLength));
        Prefix(Method(typeof(ArrayObj), "getDyn"), nameof(ArrayGet));
        Prefix(Method(typeof(GameCinematic), "onExit"), nameof(NativeSkip));
        Prefix(Method(typeof(Script), "skip"), nameof(TurboSteps));
        Prefix(Method(typeof(dc.en.mob.Boss), "isReady"), nameof(BossIsReady));
        Prefix(Method(typeof(dc.en.mob.Boss), "setReady"), nameof(BossSetReady));
        Prefix(Method(typeof(Mob), "unlockAi"), nameof(Skip));
        Prefix(Method(typeof(dc.libs.Process), "destroy"), nameof(Destroy));
        Prefix(Method(typeof(dc.libs.Process), "disposeImmediately"), nameof(Skip));
        Fields(typeof(Entity), "_level", "life", "destroyed");
        Fields(typeof(Level), "boss", "game", "viewport");
        Fields(typeof(User), "story", "itemMeta", "mainGame");
        Fields(typeof(Main), "user");
        Fields(typeof(dc.tool.StoryManager), "counters");
        Fields(typeof(dc.tool.ItemMetaManager), "permanentItems");
        Prefix(Method(typeof(dc.tool.ItemMetaManager), "hasUnlockedItem"), nameof(Unlocked));
        Prefix(Method(typeof(dc.haxe.ds.StringMap), "exists"), nameof(MapExists));
        Prefix(Method(typeof(dc.haxe.ds.StringMap), "get"), nameof(MapGet));
        Prefix(Method(typeof(dc.haxe.ds.StringMap), "set"), nameof(MapSet));
        Prefix(Method(typeof(dc.haxe.ds.StringMap), "remove"), nameof(MapRemove));
        Fields(typeof(HiddenTrigger), "used", "genericEventId");
        Fields(typeof(Level), "map");
        Fields(typeof(LevelMap), "id");
        Fields(typeof(_LevelTransition), "gotoNoLoading");
        Transitions.gotoNoLoading = new HlFunc<LevelTransition, dc.String>(level => { Trips.Add("direct " + level); return null!; });
        Prefix(typeof(HaxeProxyBase).GetProperty("HashlinkPointer", Any)!.GetMethod!, nameof(Pointer));
        Prefix(typeof(LevelTransition).GetProperty("Class", Any)!.GetMethod!, nameof(TransitionClass));
        Prefix(Method(typeof(Hero), "hasSkin"), nameof(Outfit));
        Prefix(Method(typeof(dc.tool.StoryManager), "getNpcProgress"), nameof(PriestGet));
        Prefix(Method(typeof(dc.tool.StoryManager), "setNpcProgress"), nameof(PriestSet));
        Prefix(typeof(NpcId.TickPriest).GetConstructor(Any, null, Type.EmptyTypes, null)!, nameof(Made));
        Prefix(typeof(GotoClockTower).GetConstructor(Any, null, new[] { typeof(Hero) }, null)!, nameof(ClockScene));
        Prefix(Method(typeof(ModEntry), "ApplyLocalDownedExitPenaltyIfNeeded"), nameof(DownedPenalty));
        Prefix(Method(typeof(ModEntry), "PrepareRemoteKingsForLevelTransition"), nameof(Skip));
        Prefix(Method(Find("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization"), "QuiesceForLevelTransition"), nameof(Skip));
        Prefix(Method(typeof(Hero), "cancelSkillControlLock"), nameof(Skip));
        Prefix(Method(typeof(Hero), "unlockControls"), nameof(Skip));
        Prefix(Method(typeof(ModEntry), "EnsureHeroVisibilityAfterRoomChange"), nameof(Skip));
        Prefix(Method(typeof(ModEntry), "TryCaptureBossCineHeroPosition"), nameof(Skip));
        Prefix(Method(typeof(NetNode), "SendBossHeroTeleport"), nameof(Skip));
        Prefix(Method(typeof(NetNode), "SendBossCine"), nameof(SendCine));
        Prefix(Method(typeof(NetNode), "TryConsumeBossCineLevelIds"), nameof(Consume));
        Prefix(Method(Find("TwinCells.UI.GameLanguage"), "IsRussian"), nameof(Russian));
        Prefix(Method(Find("DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI"), "PushSystemMessage"), nameof(Message));
        Prefix(Method(Find("DeadCellsMultiplayerMod.MainThreadPump"), "EnqueueClientApplication"), nameof(Skip));
        Prefix(Method(Find("DeadCellsMultiplayerMod.LobbySession"), "IsInActualRun"), nameof(InRun));
        Prefix(Method(typeof(ModEntry), "IsPreviousWorldLive"), nameof(Yes));
        Prefix(Method(Find("TwinCells.Story.ManualStoryRuntime"), "Barrier"), nameof(Yes));
        Prefix(Method(Find("DeadCellsMultiplayerMod.LobbySession"), "IsConfirmedPauseRestart"), nameof(No));
    }

    static ModEntry Entry(NetRole role)
    {
        var entry = Blank<ModEntry>();
        void Put(string name, object? value) => Field(typeof(ModEntry), name).SetValue(entry, value);
        Put("_netRole", role);
        var owner = typeof(ModEntry);
        while (owner!.GetProperty("Logger", Any | BindingFlags.DeclaredOnly) == null) owner = owner.BaseType;
        owner.GetFields(Any | BindingFlags.DeclaredOnly).Single(f => typeof(Serilog.ILogger).IsAssignableFrom(f.FieldType)).SetValue(entry, Serilog.Core.Logger.None);
        Put("levelId", "Throne");
        foreach (var name in new[] { "_pendingBossCineApplyByLevel", "_suppressBossCineEchoByLevel", "_completedBossCineLevels", "_appliedBossHeroTeleportLevels" })
            Put(name, Activator.CreateInstance(Field(typeof(ModEntry), name).FieldType));
        typeof(ModEntry).GetProperty("Instance", Any)!.SetValue(null, entry);
        var hero = Blank<Hero>();
        hero.life = 100;
        var level = Blank<Level>();
        level.boss = Blank<dc.en.mob.Boss>();
        level.boss.life = 1000;
        level.game = World;
        hero._level = level;
        ModEntry.me = hero;
        World.hero = hero;
        World.curCine = null!;
        World.controller = Blank<dc.tool.ControllerAccess>();
        World.paused = false;
        Messages.Clear(); Sent.Clear(); Trips.Clear(); inbox = null; scene = null; teardowns = 0;
        NetNode? net = null;
        if (role != NetRole.None)
        {
            net = Blank<NetNode>();
            Field(typeof(NetNode), "_useSteamTransport").SetValue(net, true); // IsAlive without a socket or SDK
            Field(typeof(NetNode), "_cts").SetValue(net, new CancellationTokenSource());
            Field(typeof(NetNode), "_role").SetValue(net, role);
        }
        ModEntry._net = net;
        Field(Find("DeadCellsMultiplayerMod.LobbySession"), "<NetRef>k__BackingField").SetValue(null, net);
        return entry;
    }
    static void Give(User user, int king, int collector, int kicked, int met, bool kingDefault = false, int priest = 0)
    {
        var story = Blank<dc.tool.StoryManager>();
        story.counters = Blank<dc.haxe.ds.StringMap>();
        var map = Map(story.counters);
        void Put(string name, int value) { if (value != 0) map[name] = value; }
        Put("kingKilled", king); Put("collectorKilled", collector); Put("kickedBackByBerserk", kicked); Put("collectorMet", met);
        Set(story, priest, "priest");
        user.story = story;
        user.itemMeta = Blank<dc.tool.ItemMetaManager>();
        Set(user.itemMeta, kingDefault, "unlocked:KingDefault");
        World.user = user;
    }

    public static int Run()
    {
        Install();
        NaturalIntros();
        StalledIntros();
        HostStillReads();
        SavedInsideIntro();
        NextWorldForgets();
        StoryVariants();
        ClockTower();
        HostVariants();
        RunEndLaunch();
        Fixtures();
        EndingNotice();
        Registered();
        Console.WriteLine($"story scenes {checks - failures}/{checks}");
        return failures;
    }

    // ---- C25 ----
    static void Drive(ModEntry entry, NativeScene s, double limit, double gapAt = double.PositiveInfinity, Action<double>? world = null)
    {
        scene = s;
        World.curCine = s.Cine;
        var tick = Method(typeof(ModEntry), "EnforceBossIntroCineControlUnlock");
        var last = Field(typeof(ModEntry), "_watchedBossIntroCineStartTick");
        for (double at = 0; at < limit && !s.Cine.destroyed; at += 0.5)
        {
            s.Update(0.5);
            world?.Invoke(at);
            // Backdate the previous frame instead of sleeping.
            double frame = at == gapAt ? 40 : 0.5;
            if ((long)last.GetValue(entry)! != 0) last.SetValue(entry, Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency * frame));
            tick.Invoke(entry, null);
        }
        World.curCine = null!;
        tick.Invoke(entry, null);
    }
    // EnterGiantRoom (f@11742) outside Training and Boss Rush: about 22.9 s of timers, "walk" and seven spoken lines
    // that wait for the player's button. Giant.setReady is the step before the last (EnterGiantRoom.hx:316).
    static NativeScene Giant(double read)
    {
        var s = new NativeScene(Blank<EnterGiantRoom>(), hasSkip: true) { ReadSeconds = read };
        s.Wait(4);
        for (int line = 0; line < 7; line++) s.Wait(2).Signal("");
        return s.Wait(5);
    }
    static void NaturalIntros()
    {
        void Row(string name, NetRole role, NativeScene s, double gapAt = double.PositiveInfinity)
        {
            var entry = Entry(role);
            Drive(entry, s, 4000, gapAt);
            Check($"C25 {name} ready={s.Ready} seconds={s.Seconds:0} teardowns={teardowns} messages={Messages.Count}",
                s.Ready && teardowns == 0 && Messages.Count == 0 && s.Steps.Count == 0);
        }
        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        {
            Row($"{role} Giant speech at reading speed", role, Giant(4));
            Row($"{role} Giant speech left open for five minutes", role, Giant(300));
            Row($"{role} long intro of plain timers", role, new NativeScene(Blank<EnterRoomBoss>(), false).Wait(45).Wait(20));
            // cine.EDBR_Dooku (f@10845): named signals of his own steps between lines that wait for the player.
            Row($"{role} Dracula speech left open for five minutes", role, new NativeScene(Blank<EDBR_Dooku>(), false) { ReadSeconds = 300 }.Wait(2).Signal("").Signal("").Wait(4));
        }
        Row("Giant speech over one frozen 40 s frame", NetRole.Host, Giant(1), gapAt: 6);
        Row("solo control", NetRole.None, Giant(300));

        // The host can win while the guest still reads. The rest of his scene must not run on a dead boss.
        void Late(string name, NativeScene s, double killed, Action<double> world)
        {
            var late = Entry(NetRole.Client);
            Drive(late, s, 4000, world: world);
            Check($"C25 the host beat {name}, the guest still reads: ended={s.Cine.destroyed} seconds={s.Seconds:0.0} ready={s.Ready} teardowns={teardowns} messages={Messages.Count}",
                s.Cine.destroyed && s.Seconds > killed && s.Seconds < killed + 2 && !s.Ready && teardowns == 1 && Messages.Count == 0);
        }
        Late("the Hand of the King", new NativeScene(Blank<EnterThroneRoomAsKing>(), false) { ReadSeconds = 300 }.Wait(2).Signal("").Signal("").Wait(5), 60, at =>
        {
            if (at == 0) { ModEntry.me._level.boss = Blank<dc.en.mob.boss.KingsHand>(); ModEntry.me._level.boss.life = 1000; }
            if (at == 60) ModEntry.me._level.boss.life = 0;
        });
        // The lethal hit leaves the Eye at 1 HP and starts GiantDeath on the host (Eye.tryToPreventDeath f@7880). The Giant
        // keeps his full life until that scene kills him, and only then does the guest hear of it.
        Late("the Giant", Giant(300), 100, at => { if (at == 100) ModEntry.me._level.boss.destroyed = true; });
    }

    // A boss does nothing and takes no damage until the host's own scene ends (HandBase.canReceiveAttack f@7762).
    static void HostStillReads()
    {
        List<string> HostLines(NativeScene s, double limit)
        {
            var host = Entry(NetRole.Host);
            Drive(host, s, limit);
            return Sent.ToList();
        }
        var on = new[] { "Throne|@boss-intro" };
        var both = new[] { "Throne|@boss-intro", "Throne|@boss-intro-end" };
        var natural = HostLines(Giant(40), 4000);
        Check($"C25 the host reports his boss scene once at each end: [{string.Join(";", natural)}]", natural.SequenceEqual(both));
        var stalled = HostLines(new NativeScene(Blank<EnterGiantRoom>(), true).Signal("walk"), 60);
        Check($"C25 the host reports the end of a stalled scene: [{string.Join(";", stalled)}]", stalled.SequenceEqual(both));

        foreach (var ru in new[] { false, true })
        {
            russian = ru;
            var guest = Entry(NetRole.Client);
            var receive = Method(typeof(ModEntry), "ApplyReceivedBossCine");
            var due = typeof(ModEntry).GetField("_hostBossIntroNoticeDue", Any);
            void Hear(params string[] lines) { inbox = lines.ToList(); receive.Invoke(guest, null); }
            void Tick() => Method(typeof(ModEntry), "EnforceBossIntroCineControlUnlock").Invoke(guest, null);
            void Later() { due?.SetValue(guest, 1L); Tick(); }
            Hear(on);
            Later();
            int alone = Messages.Count;
            World.curCine = Blank<EnterGiantRoom>();
            Hear(on);
            Later();
            int reading = Messages.Count - alone;
            World.curCine = null!;
            Tick();
            int grace = Messages.Count - alone - reading;
            Later(); Tick(); Later();
            int waiting = Messages.Count - alone - reading - grace;
            Field(typeof(ModEntry), "levelId").SetValue(guest, "Bridge");
            Later();
            Field(typeof(ModEntry), "levelId").SetValue(guest, "Throne");
            Hear(both[1]);
            Later();
            string expected = ru ? IntroRu : IntroEn;
            Check($"C25 guest waits for the host's scene ru={ru}: alone={alone} reading={reading} grace={grace} waiting={waiting} all={Messages.Count} [{Messages.FirstOrDefault()}]",
                alone == 1 && reading == 0 && grace == 0 && waiting == 2 && Messages.Count == 3 && Messages.All(m => m == expected));
        }
        russian = false;

        // The mob sync leaves the boss alone while his scene runs. Dracula's scenes are EDBR_* classes.
        Entry(NetRole.Client);
        var owned = Method(typeof(ModEntry), "IsLocalBossIntroCineActive");
        foreach (var (cine, expected) in new (GameCinematic, bool)[] { (Blank<EDBR_Dooku>(), true), (Blank<EDBR_Any>(), true), (Blank<EnterGiantRoom>(), true), (Blank<GiantNoise>(), false) })
        {
            World.curCine = cine;
            Check($"C25 {cine.GetType().Name} is a boss intro: {owned.Invoke(null, null)}", (bool)owned.Invoke(null, null)! == expected);
        }
        World.curCine = null!;
    }
    // XFIX2B Y4. The world was saved in the middle of a boss scene of the host: its trigger is used up and its boss is not ready.
    // Native code does nothing with it after a load (HiddenTrigger.trigger f@6891 ops 8-9, Boss.onReload f@4441). A trigger that
    // starts no scene is unused again (ops 3515-3516), so a used one with a boss who waits comes from such a save. The one
    // exception is Mama Tick: for a hero who knows the Tick Priest she only shows herself (ops 3664-3676) and waits for the first
    // hit (MamaTick.onDamage f@20516). MamaTick.publicEmerge f@20542 takes her out of the affect 5 that Boss.new f@4470 sets.
    static string? restoredFrom;
    static bool sceneThrows;
    static bool Restored(ref string? __result) { __result = restoredFrom; return false; }
    static bool ClassTable(object __instance, int __0, ref object? __result)
    {
        __result = Get<ArrayObj>(__instance, "bucket:" + __0);
        return false;
    }
    static T Ordinal<T>(int id) where T : class { var c = Blank<T>(); Set(c, id, "__clid"); return c; }
    static bool TriggerClass(ref _HiddenTrigger __result) { __result = Ordinal<_HiddenTrigger>(261); return false; }
    static bool MedusaClass(ref dc.en.mob._Medusa __result) { __result = Ordinal<dc.en.mob._Medusa>(512); return false; }
    static bool SurvivalClass(ref dc.en.mob._AmazonSurvival __result) { __result = Ordinal<dc.en.mob._AmazonSurvival>(444); return false; }
    static bool TacticClass(ref dc.en.mob._AmazonTactic __result) { __result = Ordinal<dc.en.mob._AmazonTactic>(445); return false; }
    static bool BrutalClass(ref dc.en.mob._AmazonBrutal __result) { __result = Ordinal<dc.en.mob._AmazonBrutal>(443); return false; }
    static bool CollectorNpcClass(ref dc.en.inter.npc._Collector __result) { __result = Ordinal<dc.en.inter.npc._Collector>(371); return false; }
    static bool OutOfReach(object __instance, int __0, ref bool __result) { __result = __0 == 5 && Get<bool>(__instance, "affect5"); return false; }
    static bool Fights(dc.en.mob.AmazonBase __instance, ref bool __result)
    { __result = __instance.inFirstBossFight || __instance.inSecondBossFight || __instance.inThirdBossFight; return false; }
    // Two rooms of one map: cells 0 to 99 and from 100 on.
    static readonly dc.level.Room NearRoom = Blank<dc.level.Room>(), FarRoom = Blank<dc.level.Room>();
    static bool RoomAt(int __0, ref dc.level.Room __result) { __result = __0 < 100 ? NearRoom : FarRoom; return false; }
    static readonly List<string> Scenes = new();
    // The other scenes of HiddenTrigger.trigger: roomMedusa ops 3742-3807, startAmazon*BossFight ops 3939-4322, roomDooku op 3216.
    static string NativeBossTrigger(HiddenTrigger self, Entity by)
    {
        if (self.used) return "used";
        if (sceneThrows) { self.used = true; throw new InvalidOperationException("scene"); }
        switch (self.genericEventId.ToString())
        {
            case "roomMedusa":
                var bucket = Get<System.Collections.IList>(Get<ArrayObj>(self._level.entitiesByClass, "bucket:13726"), "items");
                if (!bucket.OfType<dc.en.mob.Medusa>().Any(m => m.cx < 100 == self.cx < 100)) return "none";
                break;
            case "startAmazonSurvivalBossFight": case "startAmazonTacticBossFight": case "startAmazonBrutalBossFight": case "roomDooku":
                break;
            default:
                return NativeTrigger(self, by);
        }
        self.used = true;
        World.curCine = Blank<GiantNoise>();
        return self.genericEventId.ToString();
    }
    static bool TriggerCall(HiddenTrigger __instance, Entity __0)
    {
        Method(typeof(ModEntry), "Hook_HiddenTrigger_trigger").CreateDelegate<Action<Hook_HiddenTrigger.orig_trigger, HiddenTrigger, Entity>>(
            (ModEntry)typeof(ModEntry).GetProperty("Instance", Any)!.GetValue(null)!)((self, by) => Scenes.Add(NativeBossTrigger(self, by)), __instance, __0);
        return false;
    }
    // This driver has no transport. Supply the published world ticket only.
    // BossFactoryOrdering additionally exercises real CSF admission and host notices.
    static IEnumerable<CodeInstruction> DrawTicket()
    {
        var ticket = Field(typeof(NetNode), "LastDrawEpoch");
        yield return new(OpCodes.Ldarg_1);
        yield return new(OpCodes.Ldarg_0);
        yield return new(OpCodes.Ldfld, ticket);
        yield return new(OpCodes.Stobj, ticket.FieldType);
        yield return new(OpCodes.Ldc_I4_1);
        yield return new(OpCodes.Ret);
    }
    static void SavedInsideIntro()
    {
        Fields(typeof(Level), "entitiesByClass");
        Fields(typeof(Entity), "cx", "cy");
        Prefix(Method(typeof(Entity), "hasAffect"), nameof(OutOfReach));
        Prefix(Method(typeof(LevelMap), "getRoomAt"), nameof(RoomAt));
        Prefix(Method(typeof(dc.haxe.ds.IntMap), "get"), nameof(ClassTable));
        void Class(Type type, string stub)
        {
            var statics = type.GetProperty("Class", Any)!;
            Fields(statics.PropertyType, "__clid");
            Prefix(statics.GetMethod!, stub);
        }
        Class(typeof(HiddenTrigger), nameof(TriggerClass));
        Class(typeof(dc.en.mob.Medusa), nameof(MedusaClass));
        Class(typeof(dc.en.mob.AmazonSurvival), nameof(SurvivalClass));
        Class(typeof(dc.en.mob.AmazonTactic), nameof(TacticClass));
        Class(typeof(dc.en.mob.AmazonBrutal), nameof(BrutalClass));
        Class(typeof(dc.en.inter.npc.Collector), nameof(CollectorNpcClass));
        Fields(typeof(dc.en.mob.AmazonBase), "inFirstBossFight", "inSecondBossFight", "inThirdBossFight", "didTriggerDoor");
        Prefix(Method(typeof(dc.en.mob.AmazonBase), "get_inBossFight"), nameof(Fights));
        Prefix(Method(typeof(HiddenTrigger), "trigger"), nameof(TriggerCall));
        Patches.Patch(Method(typeof(NetNode), "TryReadDrawEpoch"),
            transpiler: new HarmonyMethod(typeof(StoryScenes), nameof(DrawTicket)));
        Prefix(Method(Find("TwinCells.Pairs.PairNativeIO"), "RestoredCheckpoint"), nameof(Restored));
        T Boss<T>(bool outOfReach = true) where T : dc.en.mob.Boss { var b = Blank<T>(); b.life = 1000; Set(b, outOfReach, "affect5"); return b; }
        T Servant<T>(bool outOfReach = true, bool first = false, bool third = false, bool lost = false) where T : dc.en.mob.AmazonBase
        {
            var s = Blank<T>();
            s.life = 1000; Set(s, outOfReach, "affect5"); s.inFirstBossFight = first; s.inThirdBossFight = third; s.didTriggerDoor = lost;
            return s;
        }
        // The first updates of the ready hero after Continue. usedAfter: what is left of the trigger.
        void Row(string name, NetRole role, string expected, bool restored = true, bool used = true, bool ready = false, int life = 1000,
            string id = "roomGiant", bool popup = false, dc.en.mob.Boss? boss = null, bool noBoss = false, Entity? other = null, int heroCx = 10,
            int otherCx = 12, int met = 0, bool? usedAfter = null, string? told = null, bool ru = false, int? progress = null)
        {
            var entry = Entry(role);
            russian = ru;
            var user = World.user = Blank<User>();
            Give(user, 0, 0, 0, met);
            restoredFrom = restored ? "checkpoint" : null;
            Scenes.Clear();
            var level = ModEntry.me._level;
            level.map = Blank<LevelMap>();
            if (boss != null) level.boss = boss;
            if (noBoss) level.boss = null!; else level.boss.life = life;
            ModEntry.me.cx = heroCx;
            if (ready) scene = new NativeScene(Blank<EnterGiantRoom>(), false) { Ready = true };
            var trigger = Blank<HiddenTrigger>();
            trigger._level = level; trigger.genericEventId = Text(id); trigger.used = used; trigger.cx = 11;
            // #38002 builds separate __eclids buckets. Serializer ordinals miss.
            var table = Blank<dc.haxe.ds.IntMap>();
            Set(table, Array(new[] { trigger }), "bucket:60264");
            if (other != null)
            {
                other._level = level;
                other.cx = otherCx;
                int key = other switch
                {
                    dc.en.inter.npc.Collector => 54831,
                    dc.en.mob.Medusa => 13726,
                    dc.en.mob.AmazonSurvival => 17814,
                    dc.en.mob.AmazonTactic => 52880,
                    dc.en.mob.AmazonBrutal => 38651,
                    _ => throw new ArgumentException(other.GetType().Name)
                };
                Set(table, Array(new[] { other }), "bucket:" + key);
            }
            level.entitiesByClass = table;
            var due = typeof(ModEntry).GetField("_cutIntroDue", Any);
            var replay = typeof(ModEntry).GetMethod("ReplayCutBossIntro", Any);
            due?.SetValue(entry, true); // MarkReadyHero
            void Updates() { for (int i = 0; i < 3; i++) if (due?.GetValue(entry) is true && World.curCine == null) replay!.Invoke(entry, new object[] { World, ModEntry.me }); }
            if (progress is int cleared)
            {
                var sync = Find("DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization");
                var ticket = Field(typeof(NetNode), "LastDrawEpoch");
                var run = new Guid(1, 0, 0, new byte[8]).ToString("N");
                Field(typeof(ModEntry), "levelId").SetValue(entry, "Lighthouse");
                Field(sync, "currentLevel").SetValue(null, level);
                Field(sync, "s_levelIdentityToken").SetValue(null, 952);
                ticket.SetValue(ModEntry._net, Activator.CreateInstance(ticket.FieldType, Any, null,
                    new object[] { run, 5L, 952, 1, "Lighthouse", 1.0 }, null));
                Updates(); // No current progress yet and already beyond the zone.
                Check("S1 Continue waits before rearming " + name,
                    Scenes.Count == 0 && trigger.used && due?.GetValue(entry) is true);
                string[] notices = { "@servants-ready", "@servants-survival-ended", "@servants-tactic-ended", "@servants-brutal-ended" };
                Method(typeof(ModEntry), "ReceiveHostScene").Invoke(entry,
                    new object[] { ModEntry._net!, "Lighthouse.0." + run + ".5.952.1", notices[cleared] });
            }
            popupOpen = popup;
            Updates();
            string early = string.Join(",", Scenes);
            popupOpen = false;
            Updates();
            string all = string.Join(",", Scenes);
            World.curCine = null!;
            Updates(); // the scene is over, and nothing starts it once more
            string own = Map(user.story.counters).TryGetValue("collectorMet", out var value) ? value.ToString()! : "0";
            Check($"Y4 {role} Continue, {name}: scenes=[{string.Join(",", Scenes)}] used={trigger.used} messages=[{string.Join("|", Messages)}]",
                all == expected && string.Join(",", Scenes) == expected && (!popup || early == "") && trigger.used == (usedAfter ?? used) &&
                own == met.ToString() && (told == null ? Messages.Count == 0 : Messages.Count == 1 && Messages[0].Contains(told, StringComparison.Ordinal)));
            russian = false;
        }
        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        {
            Row("saved inside the boss intro", role, "GiantNoise"); // NativeTrigger's stand-in for the scene of every other room
            Row("saved inside the boss intro, a popup is open", role, "GiantNoise", popup: true);
            Row("saved before the intro", role, "", used: false);
            Row("saved in the fight", role, "", ready: true);
            Row("the boss is dead", role, "", life: 0);
            Row("another used trigger beside a boss who waits", role, "", id: "giantNoise");
            Row("a floor that was not loaded from a save", role, "", restored: false);
            // Medusa's room is part of Dracula's Castle, and that level can have no boss of its own.
            Row("saved inside Medusa's scene", role, "roomMedusa", id: "roomMedusa", noBoss: true, other: Boss<dc.en.mob.Medusa>());
            Row("saved inside Medusa's scene, this player stands outside", role, "", id: "roomMedusa", noBoss: true, other: Boss<dc.en.mob.Medusa>(), heroCx: 200, usedAfter: false);
            Row("saved in the fight with Medusa", role, "", id: "roomMedusa", noBoss: true, other: Boss<dc.en.mob.Medusa>(false), ready: true);
            Row("Medusa of another room", role, "", id: "roomMedusa", noBoss: true, other: Boss<dc.en.mob.Medusa>(), otherCx: 200);
            // Every scene of the Servants sets affects 27, 25 and 5 for 99999 s (f@15668, f@15766, f@15870) and takes them off at its end.
            Row("saved inside the first scene of the Servants", role, "startAmazonSurvivalBossFight", id: "startAmazonSurvivalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonSurvival>(), progress: role == NetRole.Client ? 0 : null);
            if (role == NetRole.Client)
                Row("finished Survival while restoring", role, "", id: "startAmazonSurvivalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonSurvival>(), progress: 1);
            Row("saved inside their second scene", role, "startAmazonTacticBossFight", id: "startAmazonTacticBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonTactic>(), progress: role == NetRole.Client ? 1 : null);
            if (role == NetRole.Client)
                Row("finished Tactic while restoring", role, "", id: "startAmazonTacticBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonTactic>(), progress: 2);
            Row("saved inside their third scene", role, "startAmazonBrutalBossFight", id: "startAmazonBrutalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonBrutal>(), progress: role == NetRole.Client ? 2 : null);
            if (role == NetRole.Client)
                Row("finished Brutal while restoring", role, "", id: "startAmazonBrutalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonBrutal>(), progress: 3);
            Row("saved in the first fight with a Servant", role, "", id: "startAmazonSurvivalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonSurvival>(false, first: true));
            Row("a Servant rests in the third fight", role, "", id: "startAmazonBrutalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonBrutal>(third: true));
            Row("a Servant has fled from her first fight", role, "", id: "startAmazonSurvivalBossFight", noBoss: true, other: Servant<dc.en.mob.AmazonSurvival>(lost: true));
            Row("saved inside Mama Tick's scene", role, "EnterRoomBoss", id: "roomMamaTick", boss: Boss<dc.en.mob.boss.MamaTick>());
            Row("Mama Tick has come out and waits for the first hit", role, "", id: "roomMamaTick", boss: Boss<dc.en.mob.boss.MamaTick>(false));
            // MeetCollectorEnd (f@17132) sets the counter at once and removes the Collector's NPC at its end.
            Row("saved inside the first meeting with the Collector", role, "MeetCollectorEnd", id: "roomCollectorBoss", boss: Boss<dc.en.mob.boss.Collector>(), other: Blank<dc.en.inter.npc.Collector>(), met: 1);
            Row("saved inside a later meeting with the Collector", role, "StartCollectorFightAlt", id: "roomCollectorBoss", boss: Boss<dc.en.mob.boss.Collector>());
            Row("saved inside Dracula's first scene", role, "roomDooku", id: "roomDooku", boss: Boss<dc.en.mob.boss.Dooku>());
            // SpawnTheBeast.spawn (f@13091 op 32) makes the beast Level.boss in the middle of FakeKillDooku.
            Row("saved while Dracula turns into the beast", role, "", id: "roomDooku", boss: Boss<dc.en.mob.boss.DookuBeast>(), told: "Please start a new run.");
            Row("saved while Dracula turns into the beast, Russian", role, "", id: "roomDooku", boss: Boss<dc.en.mob.boss.DookuBeast>(), told: "Начните новый забег.", ru: true);
            sceneThrows = true;
            Row("the scene fails", role, "");
            sceneThrows = false;
        }
        restoredFrom = null;
        bool Uses(string method, string member) => PatchProcessor.GetOriginalInstructions(Method(typeof(ModEntry), method))
            .Any(i => (i.operand as MemberInfo)?.Name == member);
        Check("Y4 the ready hero asks for the repair, and the frame does it",
            Uses("MarkReadyHero", "_cutIntroDue") && Uses("OnFrameUpdate", "_cutIntroDue") && Uses("OnFrameUpdate", "ReplayCutBossIntro"));
    }

    // XFIX2B Y5. Both players are back in the lobby and continue on the same level.
    static void NextWorldForgets()
    {
        void World2(ModEntry guest)
        {
            var net = ModEntry._net;
            ModEntry._net = null; // the queues of the connection have their own rows (Test-PairRunEnd)
            typeof(ModEntry).GetMethod("ForgetEndedWorld", Any)!.Invoke(null, null);
            ModEntry._net = net;
        }
        var receive = Method(typeof(ModEntry), "ApplyReceivedBossCine");
        var due = Field(typeof(ModEntry), "_hostBossIntroNoticeDue");

        var left = Entry(NetRole.Client);
        inbox = new List<string> { "Throne|@boss-intro" }; receive.Invoke(left, null);
        World2(left); // the host's scene goes on without him, and nobody tells him that it ended
        due.SetValue(left, 1L);
        Method(typeof(ModEntry), "EnforceBossIntroCineControlUnlock").Invoke(left, null);
        Check($"Y5 a boss scene of the ended world holds nobody back in the next one: messages={Messages.Count}", Messages.Count == 0);

        var glitch = Entry(NetRole.Client);
        Field(typeof(ModEntry), "levelId").SetValue(glitch, "PrisonStart");
        var hero = ModEntry.me; Hide();
        inbox = new List<string> { "PrisonStart|@clock-tower" }; receive.Invoke(glitch, null);
        World2(glitch); Hide(false);
        for (int i = 0; i < 3; i++) receive.Invoke(glitch, null);
        Check($"Y5 the host's trip to the Clock Room ends with its world: trips=[{string.Join(",", Trips)}]", ReferenceEquals(hero, ModEntry.me) && Trips.Count == 0);

        var played = Entry(NetRole.Host);
        var levels = (HashSet<string>)Field(typeof(ModEntry), "_completedBossCineLevels").GetValue(played)!;
        levels.Add("Throne");
        World2(played);
        Check($"Y5 the host announces the boss scene of the next world again: closed=[{string.Join(",", levels)}]", levels.Count == 0);
    }

    static void StalledIntros()
    {
        static bool Told(bool ru) => Messages.Count == 1 && (ru ? Messages[0].Any(c => c is >= 'а' and <= 'я') : Messages[0].StartsWith("Boss intro stalled", StringComparison.Ordinal));
        void Row(string name, NativeScene s, bool ready, int hard, bool noController = false, bool noBoss = false)
        {
            foreach (var role in new[] { NetRole.Host, NetRole.Client })
            {
                var entry = Entry(role);
                if (noController) World.controller = null!;
                if (noBoss) ModEntry.me._level.boss = null!;
                var copy = new NativeScene((GameCinematic)Blank(s.Cine.GetType()), s.HasSkip)
                    { SkipThrows = s.SkipThrows, StepsThrow = s.StepsThrow, Frozen = s.Frozen, ReadSeconds = s.ReadSeconds };
                foreach (virtual_f_s_t_ step in s.Steps) { if (step.s is { } signal) copy.Signal(signal.ToString()); else copy.Wait(step.t); }
                Drive(entry, copy, 120);
                // At least 30 s without progress, then the game's own end of the scene.
                Check($"C25 {role} {name} ready={copy.Ready} ended={copy.Cine.destroyed} seconds={copy.Seconds:0} teardowns={teardowns} messages=[{string.Join("|", Messages)}]",
                    copy.Cine.destroyed && copy.Ready == ready && teardowns == hard && (copy.Frozen || copy.Seconds is >= 30 and <= 40) &&
                    Told(ru: false));
            }
        }
        Row("walk signal never comes, native skip", new NativeScene(Blank<EnterGiantRoom>(), true).Wait(2).Signal("walk").Wait(5), true, 0);
        Row("animation signal never comes, no native skip", new NativeScene(Blank<EnterThroneRoom>(), false).Wait(2).Signal("anim").Wait(5), true, 0);
        Row("Dracula, signal never comes, native skip", new NativeScene(Blank<EDBR_Dooku>(), true).Wait(2).Signal("next1").Wait(5), true, 0);
        Row("Dracula, signal never comes, first visit without a skip", new NativeScene(Blank<EDBR_Any>(), false).Wait(2).Signal("next1").Wait(5), true, 0);
        Row("line nobody can close: no controller", new NativeScene(Blank<EnterGiantRoom>(), true).Wait(2).Signal("").Wait(5), true, 0, noController: true);
        Row("scene is not updated", new NativeScene(Blank<EnterGiantRoom>(), true) { Frozen = true }.Wait(2).Wait(5), true, 0);
        Row("skip callback throws", new NativeScene(Blank<EnterGiantRoom>(), true) { SkipThrows = true }.Wait(2).Signal("walk"), true, 1);
        Row("remaining step throws", new NativeScene(Blank<EnterThroneRoom>(), false) { StepsThrow = true }.Wait(2).Signal("anim"), true, 1);
        Row("boss is gone, no native skip", new NativeScene(Blank<EnterThroneRoom>(), false).Wait(2).Signal("anim"), false, 1, noBoss: true);

        russian = true;
        var ru = Entry(NetRole.Host);
        Drive(ru, new NativeScene(Blank<EnterGiantRoom>(), true).Signal("walk"), 60);
        Check($"C25 Russian text [{string.Join("|", Messages)}]", Told(ru: true));
        russian = false;

        var paused = Entry(NetRole.Host);
        var held = new NativeScene(Blank<EnterGiantRoom>(), true).Signal("walk");
        World.paused = true;
        Drive(paused, held, 120);
        Check($"C25 paused game is not a stall ended={held.Cine.destroyed}", !held.Cine.destroyed && teardowns == 0);
        World.paused = false;
    }
    static object Blank(Type type) { var v = RuntimeHelpers.GetUninitializedObject(type); GC.SuppressFinalize(v); return v; }

    // ---- C27 ----
    // en.inter.HiddenTrigger.trigger (f@6891): ops 2807-2932 roomBerserk, 3120-3160 roomCollectorBoss, 3611-3679
    // roomMamaTick, 1221-1306 checkGlitchNeeded. All read level.game.user. fixedUpdate (f@6893 ops 88-162) calls it for
    // every member of the hero team inside the zone. checkGlitchNeeded alone casts that member to Hero without asking.
    static string NativeTrigger(HiddenTrigger self, Entity by)
    {
        if (self.used) return "used";
        self.used = true;
        if (by is not Hero && self.genericEventId.ToString() is "roomBerserk" or "roomCollectorBoss" or "roomMamaTick")
        {
            self.used = false;
            return "none";
        }
        var user = self._level.game.user;
        var counters = Map(user.story.counters);
        int Read(string name) => counters.TryGetValue(name, out var v) ? Convert.ToInt32(v) : 0;
        bool kingLocked = !Get<bool>(user.itemMeta, "unlocked:KingDefault");
        GameCinematic? cine;
        switch (self.genericEventId.ToString())
        {
            case "roomBerserk":
                cine = Read("kingKilled") == 1 && Read("collectorKilled") == 1 && Read("kickedBackByBerserk") != 1 && kingLocked
                    ? Blank<EnterTimeKeeperRoomFirst>() : Blank<EnterRoomBoss>();
                break;
            case "roomCollectorBoss":
                if (Read("collectorMet") == 1) cine = Blank<StartCollectorFightAlt>();
                else { counters["collectorMet"] = 1; cine = Blank<MeetCollectorEnd>(); } // MeetCollectorEnd.hx:46
                break;
            case "roomMamaTick":
                if (Get<int>(user.story, "priest") > 0) return "publicEmerge";
                cine = Blank<EnterRoomBoss>();
                break;
            case "checkGlitchNeeded": // the run after the first Collector kill, before the kick-back
                if (!kingLocked || Read("kickedBackByBerserk") == 1 || Read("collectorKilled") != 1) return "none";
                if (by is not Hero) throw new InvalidCastException("Can't cast en.KingSkin to en.Hero");
                cine = Blank<GotoClockTower>(); // its onDispose leaves for TopClockTower
                break;
            default:
                cine = Blank<GiantNoise>();
                break;
        }
        World.curCine = cine;
        return cine.GetType().Name;
    }
    static void StoryVariants()
    {
        var hardening = Find("DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening");
        var build = Method(hardening, "BuildLocalPermanentProgressPayload");
        var receive = Method(hardening, "ReceiveRuneProgress");
        var reset = Method(hardening, "ResetSessionState");
        var pending = (HashSet<string>)Field(hardening, "PendingPermanentItems").GetValue(null)!;
        // King killed, Collector killed, kicked back, Collector met.
        string Payload((int King, int Collector, int Kicked, int Met, bool KingDefault) host)
        {
            Entry(NetRole.Host);
            Give(Blank<User>(), host.King, host.Collector, host.Kicked, host.Met, host.KingDefault);
            return (string)build.Invoke(null, null)!;
        }
        bool Due(string payload, bool due) => payload.Split(',').Contains(due ? "@kickback=1" : "@kickback=0") && !payload.Contains(due ? "@kickback=0" : "@kickback=1");
        (string Scene, Dictionary<string, object> Own, HiddenTrigger Trigger) Fire(NetRole role, string? hostPayload, string id,
            (int King, int Collector, int Kicked, int Met) own, Entity? by = null)
        {
            reset.Invoke(null, null);
            var entry = Entry(role);
            if (role == NetRole.Client && hostPayload != null) receive.Invoke(null, new object[] { hostPayload });
            var user = Blank<User>();
            Give(user, own.King, own.Collector, own.Kicked, own.Met);
            var trigger = Blank<HiddenTrigger>();
            trigger._level = ModEntry.me._level;
            trigger.genericEventId = Text(id);
            string result = "refused";
            var hook = Method(typeof(ModEntry), "Hook_HiddenTrigger_trigger")
                .CreateDelegate<Action<Hook_HiddenTrigger.orig_trigger, HiddenTrigger, Entity>>(entry);
            try { hook((self, dh) => result = NativeTrigger(self, dh), trigger, by ?? ModEntry.me); }
            catch (InvalidCastException ex) { result = ex.Message; }
            return (result, Map(user.story.counters), trigger);
        }
        static string Story(Dictionary<string, object> map) => string.Join(",", map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));

        var fresh = Payload((0, 0, 0, 0, false));
        var kickBack = Payload((1, 1, 0, 1, false));
        var done = Payload((1, 1, 1, 1, false));
        var kingOutfit = Payload((1, 1, 0, 1, true));

        Check($"C27 host entries fresh=[{fresh}] due=[{kickBack}] done=[{done}] outfit=[{kingOutfit}]",
            Due(fresh, false) && Due(kickBack, true) && Due(done, false) && Due(kingOutfit, false));
        const string OwnDue = "collectorKilled=1,collectorMet=1,kingKilled=1";
        foreach (var (name, payload) in new[] { ("fresh", fresh), ("already kicked back", done), ("with the King outfit", kingOutfit), ("unknown", null!) })
        {
            var (chosen, own, _) = Fire(NetRole.Client, payload, "roomBerserk", (1, 1, 0, 1));
            Check($"C27 guest with a due kick-back, host {name}: scene={chosen} own=[{Story(own)}] messages={Messages.Count}",
                chosen == "EnterRoomBoss" && Story(own) == OwnDue && Messages.Count == 0);
        }
        foreach (var own in new[] { (1, 1, 0, 1), (0, 0, 0, 0) })
        {
            var (chosen, after, trigger) = Fire(NetRole.Client, kickBack, "roomBerserk", own);
            Check($"C27 guest own={own}, host kick-back is due: scene={chosen} used={trigger.used} own=[{Story(after)}] messages=[{string.Join("|", Messages)}]",
                chosen == "refused" && trigger.used && Messages.SequenceEqual(new[] { RunEndEn }) &&
                Story(after) == (own.Item1 == 1 ? OwnDue : ""));
        }
        foreach (var payload in new[] { fresh, kickBack })
        {
            var (chosen, own, trigger) = Fire(NetRole.Client, payload, "checkGlitchNeeded", (1, 1, 0, 1));
            Check($"C27 guest's own glitch does not leave the shared level: host due={payload == kickBack} scene={chosen} used={trigger.used} sent={Sent.Count} messages={Messages.Count}",
                chosen == "refused" && trigger.used && Sent.Count == 0 && Messages.Count == 0 && Story(own) == OwnDue);
        }
        {
            var (chosen, _, _) = Fire(NetRole.Client, fresh, "giantNoise", (1, 0, 0, 0));
            Check($"C27 other guest scenes stay native: scene={chosen}", chosen == "GiantNoise");
        }
        // GhostHero puts the partner's avatar, a KingSkin, into the hero team.
        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        {
            var (chosen, _, trigger) = Fire(role, role == NetRole.Client ? kickBack : null, "checkGlitchNeeded", (1, 1, 0, 1), Blank<KingSkin>());
            Check($"C27 {role} the partner's avatar walks into the glitch first: scene={chosen} used={trigger.used} sent={Sent.Count}",
                chosen == "refused" && !trigger.used && Sent.Count == 0);
            (chosen, _, trigger) = Fire(role, role == NetRole.Client ? kickBack : null, "roomBerserk", (1, 1, 0, 1), Blank<KingSkin>());
            Check($"C27 {role} the partner's avatar walks into her room first: scene={chosen} used={trigger.used} messages={Messages.Count}",
                chosen == "none" && !trigger.used && Messages.Count == 0);
        }
        foreach (var role in new[] { NetRole.Host, NetRole.None })
        {
            var (chosen, own, _) = Fire(role, null, "roomBerserk", (1, 1, 0, 1));
            Check($"C27 {role} keeps his own kick-back: scene={chosen} own=[{Story(own)}] sent=[{string.Join(";", Sent)}]",
                chosen == "EnterTimeKeeperRoomFirst" && Story(own) == OwnDue && Sent.Count(s => s.EndsWith("|@run-ending", StringComparison.Ordinal)) == (role == NetRole.Host ? 1 : 0));
            if (role == NetRole.Host)
            {
                // Another zone under the running scene: trigger returns at once and stays unused (ops 0-7), every tick.
                var other = Blank<HiddenTrigger>();
                other._level = ModEntry.me._level;
                other.genericEventId = Text("showHUD");
                var again = Method(typeof(ModEntry), "Hook_HiddenTrigger_trigger")
                    .CreateDelegate<Action<Hook_HiddenTrigger.orig_trigger, HiddenTrigger, Entity>>((ModEntry)typeof(ModEntry).GetProperty("Instance", Any)!.GetValue(null)!);
                Sent.Clear();
                for (int tick = 0; tick < 30; tick++) again((_, _) => { }, other, ModEntry.me);
                Check($"C27 the notice is sent once, not per tick: more={Sent.Count}", Sent.Count == 0);
            }
            (chosen, _, _) = Fire(role, null, "checkGlitchNeeded", (1, 1, 0, 1));
            Check($"C27 {role} keeps his own glitch: scene={chosen} sent=[{string.Join(";", Sent)}]",
                chosen == "GotoClockTower" && Sent.SequenceEqual(role == NetRole.Host ? new[] { "Throne|@clock-tower" } : System.Array.Empty<string>()));
            (chosen, _, _) = Fire(role, null, "checkGlitchNeeded", (1, 1, 1, 1));
            Check($"C27 {role} no glitch after the kick-back: scene={chosen} sent={Sent.Count}", chosen == "none" && Sent.Count == 0);
        }
        reset.Invoke(null, null);
        receive.Invoke(null, new object[] { string.IsNullOrEmpty(kickBack) ? "LadderKey" : "LadderKey," + kickBack });
        Check($"C27 the host story is not an unlock: pending=[{string.Join(",", pending)}]", pending.SetEquals(new[] { "LadderKey" }));
        reset.Invoke(null, null);
    }
    // The host's glitch in the Prisoners' Quarters moves only the host. A guest leaves a level only by a host commit, and
    // this trip has none. The guest must follow on his own PC.
    static void ClockTower()
    {
        var receive = Method(typeof(ModEntry), "ApplyReceivedBossCine");
        ModEntry Guest(string level = "PrisonStart")
        {
            var entry = Entry(NetRole.Client);
            Field(typeof(ModEntry), "levelId").SetValue(entry, level);
            return entry;
        }
        void Frames(ModEntry entry, int count = 3) { for (int i = 0; i < count; i++) receive.Invoke(entry, null); }
        void Row(string name, Action<ModEntry> before, Action<ModEntry>? after, string early, string late, string level = "PrisonStart")
        {
            var entry = Guest(level);
            before(entry);
            inbox = new List<string> { "PrisonStart|@clock-tower" };
            Frames(entry);
            string first = string.Join(",", Trips);
            after?.Invoke(entry);
            Frames(entry);
            string all = string.Join(",", Trips);
            Check($"C27 guest follows the host to the Clock Room, {name}: first=[{first}] all=[{all}]", first == early && all == late);
        }
        Row("standing free", _ => { }, null, "scene", "scene");
        Row("in another scene", _ => World.curCine = Blank<GiantNoise>(), _ => World.curCine = null!, "", "scene");
        Row("without a hero yet", _ => Hide(), _ => Hide(false), "", "scene");
        Row("downed", e => Field(typeof(ModEntry), "_localFakeDead").SetValue(e, true), null, "penalty,direct TopClockTower", "penalty,direct TopClockTower");
        clockFails = true;
        Row("after his scene failed", _ => { }, null, "direct TopClockTower", "direct TopClockTower");
        clockFails = false;
        Row("already there", _ => { }, null, "", "", level: "TopClockTower");
        Row("while a restart replaces the world", _ => Field(typeof(NetNode), "_restartPending").SetValue(ModEntry._net, 1),
            _ => Field(typeof(NetNode), "_restartPending").SetValue(ModEntry._net, 0), "", "");
        Row("over a connection that is gone", _ => Hide(), e => { Hide(false); var old = ModEntry._net; Entry(NetRole.Client); ModEntry._net = Blank<NetNode>(); foreach (var f in new[] { "_useSteamTransport", "_cts", "_role" }) Field(typeof(NetNode), f).SetValue(ModEntry._net, Field(typeof(NetNode), f).GetValue(old)); }, "", "");
    }
    static Hero? hidden;
    static void Hide(bool hide = true)
    {
        if (hide) { hidden = ModEntry.me; ModEntry.me = null!; World.hero = null!; }
        else { ModEntry.me = hidden!; World.hero = hidden!; }
    }

    // The Collector's Observatory is built from collectorMet: Level.spawnCustomEntity (f@2394 op 781) puts his NPC there for
    // the first meeting, attachMob (f@2366 op 54) places the boss, CureMachine.initGfx (f@17134) shows the used machine.
    // spawnEntitiesInAllRooms and finalizeCreation wrap all three. Scene and room must follow the host's story together.
    static void HostVariants()
    {
        var hardening = Find("DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening");
        var build = Method(hardening, "BuildLocalPermanentProgressPayload");
        var receive = Method(hardening, "ReceiveRuneProgress");
        var reset = Method(hardening, "ResetSessionState");
        string Payload(int met, int priest)
        {
            Entry(NetRole.Host);
            Give(Blank<User>(), 1, 0, 0, met, priest: priest);
            return (string)build.Invoke(null, null)!;
        }
        // Returns what each builder and the trigger saw, and the guest's own story afterwards.
        string Play(NetRole role, string? hostPayload, string map, string id, int ownMet, int ownPriest, string? changed = null)
        {
            reset.Invoke(null, null);
            var entry = Entry(role);
            if (hostPayload != null) receive.Invoke(null, new object[] { hostPayload });
            var user = Blank<User>();
            Give(user, 1, 0, 0, ownMet, priest: ownPriest);
            var level = ModEntry.me._level;
            level.map = Blank<LevelMap>();
            level.map.id = Text(map);
            var seen = new List<string>();
            void Look() => seen.Add(Map(user.story.counters).TryGetValue("collectorMet", out var v) && Convert.ToInt32(v) == 1 ? "met" : "new");
            if (typeof(ModEntry).GetMethod("Hook_Level_spawnEntitiesInAllRooms", Any) is { } spawn)
                spawn.CreateDelegate<Action<dc.pr.Hook_Level.orig_spawnEntitiesInAllRooms, Level, dc.libs.Rand, ArrayObj, LevelTransition>>(entry)((_, _, _, _) => Look(), level, null!, null!, null!);
            else Look();
            if (typeof(ModEntry).GetMethod("Hook_Level_finalizeCreation", Any) is { } finish)
                finish.CreateDelegate<Action<dc.pr.Hook_Level.orig_finalizeCreation, Level>>(entry)(_ => Look(), level);
            else Look();
            if (changed != null) receive.Invoke(null, new object[] { changed });
            var trigger = Blank<HiddenTrigger>();
            trigger._level = level;
            trigger.genericEventId = Text(id);
            Method(typeof(ModEntry), "Hook_HiddenTrigger_trigger").CreateDelegate<Action<Hook_HiddenTrigger.orig_trigger, HiddenTrigger, Entity>>(entry)
                ((self, dh) => seen.Add(NativeTrigger(self, dh)), trigger, ModEntry.me);
            var after = Map(user.story.counters);
            seen.Add("own " + (after.TryGetValue("collectorMet", out var own) ? own.ToString() : "-") + "/" + Get<int>(user.story, "priest"));
            return string.Join(",", seen);
        }
        void Row(string name, string result, string expected) => Check($"C27 {name}: [{result}]", result == expected);
        const string First = "MeetCollectorEnd", Repeat = "StartCollectorFightAlt";
        foreach (var hostMet in new[] { 0, 1 })
            foreach (var ownMet in new[] { 0, 1 })
                Row($"Collector host met={hostMet} guest met={ownMet}", Play(NetRole.Client, Payload(hostMet, 0), "Observatory", "roomCollectorBoss", ownMet, 0),
                    (hostMet == 1 ? "met,met," + Repeat : "new,new," + First) + (hostMet == 1 && ownMet == 0 ? ",own -/0" : ",own 1/0"));
        Row("the host meets him while the guest walks in", Play(NetRole.Client, Payload(0, 0), "Observatory", "roomCollectorBoss", 1, 0, Payload(1, 0)), "new,new," + First + ",own 1/0");
        Row("Collector, host story unknown", Play(NetRole.Client, null, "Observatory", "roomCollectorBoss", 1, 0), "met,met," + Repeat + ",own 1/0");
        Row("Collector, host plays his own story", Play(NetRole.Host, null, "Observatory", "roomCollectorBoss", 0, 0), "new,new," + First + ",own 1/0");
        Row("Collector alone", Play(NetRole.None, null, "Observatory", "roomCollectorBoss", 1, 0), "met,met," + Repeat + ",own 1/0");
        foreach (var hostPriest in new[] { 0, 2 })
            foreach (var ownPriest in new[] { 0, 3 })
                Row($"Mama Tick host progress={hostPriest} guest progress={ownPriest}", Play(NetRole.Client, Payload(0, hostPriest), "SwampHeart", "roomMamaTick", 0, ownPriest),
                    "new,new," + (hostPriest > 0 ? "publicEmerge" : "EnterRoomBoss") + $",own -/{ownPriest}");
        Row("Mama Tick, host story unknown", Play(NetRole.Client, null, "SwampHeart", "roomMamaTick", 0, 3), "new,new,publicEmerge,own -/3");
        reset.Invoke(null, null);
    }

    // Main.launchGame from a story callback, for example #12738 of EnterTimeKeeperRoomFirst: endMainGame, writeSave,
    // launchGame(NewGame, fast=true, 1.5).
    static void RunEndLaunch()
    {
        var launch = Method(Find("DeadCellsMultiplayerMod.LobbySession"), "OnMainLaunchGame")
            .CreateDelegate<Action<Hook_Main.orig_launchGame, Main, LaunchMode, bool?, double?>>();
        void Row(string name, NetRole role, bool running, bool? fast, bool actualRun, int calls, bool told)
        {
            Entry(role);
            var user = Blank<User>();
            user.mainGame = running ? World : null!;
            MainMe.user = user;
            inRun = actualRun;
            int native = 0;
            launch((m, mode, f, duration) => native++, MainMe, Blank<LaunchMode.NewGame>(), fast, fast == null ? 0.8 : 1.5);
            Check($"C27 {name}: orig={native} messages=[{string.Join("|", Messages)}]",
                native == calls && Messages.SequenceEqual(told ? new[] { RunEndEn } : System.Array.Empty<string>()));
        }
        Row("guest story callback launches nothing", NetRole.Client, false, true, true, 0, true);
        Row("guest first launch from the lobby", NetRole.Client, false, null, false, 1, false);
        Row("guest launch of a run that goes on", NetRole.Client, true, true, true, 1, false);
        Row("solo ending launches", NetRole.None, false, true, true, 1, false);
        inRun = false;
    }

    // ---- C29 ----
    static void Fixtures()
    {
        // Throne.onActivate (f@9711): set_targetable(false), then KillKingCinem with nextScene as its callback.
        void Throne(NetRole role, bool ru)
        {
            russian = ru;
            var entry = Entry(role);
            var throne = Blank<Throne>();
            Set(throne, true, "targetable");
            int credits = 0;
            void Native(Throne self, Hero hero, bool _)
            {
                Set(self, false, "targetable");
                var ctor = Method(typeof(ModEntry), "Hook__KillKingCinem__constructor__")
                    .CreateDelegate<Action<Hook__KillKingCinem.orig___constructor__, KillKingCinem, HlAction>>(entry);
                ctor((e, tween) => credits++, Blank<KillKingCinem>(), null!);
            }
            if (typeof(ModEntry).GetMethod("Hook_Throne_onActivate", Any) is { } hook)
                hook.CreateDelegate<Action<Hook_Throne.orig_onActivate, Throne, Hero, bool>>(entry)(Native, throne, ModEntry.me, false);
            else Native(throne, ModEntry.me, false);
            bool guest = role == NetRole.Client;
            bool usable = Get<bool>(throne, "targetable");
            Check($"C29 {role} throne ru={ru}: usable={usable} ending={credits} messages=[{string.Join("|", Messages)}]",
                usable == guest && credits == (guest ? 0 : 1) &&
                Messages.SequenceEqual(guest ? new[] { ru ? RunEndRu : RunEndEn } : System.Array.Empty<string>()));
            russian = false;
        }
        Throne(NetRole.Client, false);
        Throne(NetRole.Client, true);
        Throne(NetRole.Host, false);
        Throne(NetRole.None, false);

        // HomonFountain (f@14269) and TopLighthouseGetAway (f@14577) build scenes that end the run for a homunculus. With
        // five Boss Cells, or the lighthouse key, a head that is still on the body only hears that the drain is blocked.
        void Exit<TSelf, TOrig, TCine, TCtor>(string name, NetRole role, string activation, string constructor, bool blocked,
            Func<Action, TOrig> native, Func<Action, TCtor> build) where TSelf : class where TOrig : Delegate where TCine : GameCinematic where TCtor : Delegate
        {
            var entry = Entry(role);
            int ended = 0, said = 0;
            void Body()
            {
                if (blocked) { said++; return; }
                var cine = Blank<TCine>();
                void Construct() { ended++; World.curCine = cine; }
                if (typeof(ModEntry).GetMethod(constructor, Any) is { } ctor) ctor.Invoke(entry, new object?[] { build(Construct), cine });
                else Construct();
            }
            if (typeof(ModEntry).GetMethod(activation, Any) is { } hook) hook.Invoke(entry, new object?[] { native(Body), Blank<TSelf>(), null });
            else Body();
            bool refused = role == NetRole.Client && !blocked;
            Check($"C27 {role} {name} blocked={blocked}: ended={ended} said={said} sent={Sent.Count} messages=[{string.Join("|", Messages)}]",
                ended == (blocked || refused ? 0 : 1) && said == (blocked ? 1 : 0) && Sent.Count == (role == NetRole.Host && !blocked ? 1 : 0) &&
                Messages.SequenceEqual(refused ? new[] { RunEndEn } : System.Array.Empty<string>()));
        }
        foreach (var role in new[] { NetRole.Client, NetRole.Host, NetRole.None })
            foreach (var blocked in new[] { false, true })
            {
                Exit<HomonFountain, Hook_HomonFountain.orig_onActivateHomunculus, HomunculusFountainExit, Hook__HomunculusFountainExit.orig___constructor__>("homunculus fountain", role,
                    "Hook_HomonFountain_onActivateHomunculus", "Hook__HomunculusFountainExit__constructor__", blocked, run => (_, _) => run(), run => _ => run());
                Exit<TopLighthouseGetAway, Hook_TopLighthouseGetAway.orig_onActivateHomunculus, LighthousePipeExit, Hook__LighthousePipeExit.orig___constructor__>("lighthouse pipe", role,
                    "Hook_TopLighthouseGetAway_onActivateHomunculus", "Hook__LighthousePipeExit__constructor__", blocked, run => (_, _) => run(), run => _ => run());
            }
    }
    static void EndingNotice()
    {
        List<string> Host(Action<ModEntry> scene) { var entry = Entry(NetRole.Host); scene(entry); return Sent.ToList(); }
        void Guest(string name, List<string> lines, bool ru, bool story = false)
        {
            russian = ru;
            var entry = Entry(NetRole.Client);
            inbox = lines.ToList();
            Method(typeof(ModEntry), "ApplyReceivedBossCine").Invoke(entry, null);
            var waiting = (System.Collections.IDictionary)Field(typeof(ModEntry), "_pendingBossCineApplyByLevel").GetValue(entry)!;
            Check($"C29 {name} ru={ru}: sent=[{string.Join(";", lines)}] guest=[{string.Join("|", Messages)}] waiting={waiting.Count}",
                lines.Count == 1 && Messages.SequenceEqual(new[] { story ? ru ? StoryEndRu : StoryEndEn : ru ? EndingRu : EndingEn }) && waiting.Count == 0);
            russian = false;
        }
        TDelegate Ctor<TDelegate>(ModEntry entry, string name) where TDelegate : Delegate => Method(typeof(ModEntry), name).CreateDelegate<TDelegate>(entry);
        var king = Host(e => Ctor<Action<Hook__KillKingCinem.orig___constructor__, KillKingCinem, HlAction>>(e, "Hook__KillKingCinem__constructor__")((_, _) => { }, Blank<KillKingCinem>(), null!));
        Guest("King ending", king, false);
        Guest("King ending", king, true);
        void Collector(ModEntry e) => Ctor<Action<Hook__EndCollectorPreSmash.orig___constructor__, EndCollectorPreSmash, dc.en.mob.Boss, HlAction>>(e, "Hook__EndCollectorPreSmash__constructor__")((_, _, _) => { }, Blank<EndCollectorPreSmash>(), null!, null!);
        Guest("Collector ending", Host(Collector), false);
        // In the King outfit (f@29225) this scene leads to DoubleHero, whose credits end on the title screen (f@10674, f@10675).
        var last = Host(e => { Set(ModEntry.me, "king", "outfit"); Collector(e); });
        Guest("Collector ending in the King outfit", last, false, story: true);
        Guest("Collector ending in the King outfit", last, true, story: true);
        Guest("Queen ending", Host(e => Ctor<Action<dc.cine.queen.Hook__KillQueenCinem.orig___constructor__, dc.cine.queen.KillQueenCinem>>(e, "Hook__KillQueenCinem__constructor__")(_ => { }, Blank<dc.cine.queen.KillQueenCinem>())), false);
        Guest("Dracula ending", Host(e => Ctor<Action<dc.cine.dlcp.Hook__KillDookuBeastCinem.orig___constructor__, dc.cine.dlcp.KillDookuBeastCinem>>(e, "Hook__KillDookuBeastCinem__constructor__")(_ => { }, Blank<dc.cine.dlcp.KillDookuBeastCinem>())), false);
        var giant = Host(e => Ctor<Action<Hook__GiantDeath.orig___constructor__, GiantDeath, Hero>>(e, "Hook__GiantDeath__constructor__")((_, _) => { }, Blank<GiantDeath>(), null!));
        Check($"C29 a boss death that is no ending stays silent sent={giant.Count}", giant.Count == 0);
    }

    // The hooks must also be installed. The installer needs the game, so read which hook events it subscribes.
    static void Registered()
    {
        var install = typeof(ModEntry).GetMethods(Any).Single(m => m.Name.EndsWith("OnAdvancedModuleInitializing", StringComparison.Ordinal));
        var events = PatchProcessor.GetOriginalInstructions(install).Select(i => i.operand as MethodInfo).Where(m => m != null)
            .Select(m => m!.DeclaringType!.Name + "." + m.Name).ToHashSet();
        foreach (var name in new[] { "Hook_Throne.add_onActivate", "Hook__HomunculusFountainExit.add___constructor__", "Hook__LighthousePipeExit.add___constructor__",
            "Hook_Level.add_spawnEntitiesInAllRooms", "Hook_Level.add_finalizeCreation" })
            Check($"C27 C29 installed {name}", events.Contains(name));
    }
}
