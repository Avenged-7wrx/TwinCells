// One PC with the built mod on it. The game's skills, cooldowns, brain locks and scenes run from its bytecode (Vm.cs). The mod's hooks sit
// where DCCM puts them, around the body of the function. Modelled by hand: containers, clips, timers, damage and the clock.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.cine;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.skill;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using HashlinkNET.Bytecode;
using HaxeProxy.Runtime;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Cooldown = dc.tool.Cooldown;
using Entity = dc.Entity;
using IntMap = dc.haxe.ds.IntMap;
using Type = System.Type;

public static partial class BossCueChecks
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Harmony Hooks = new("TwinCells.Offline.BossCues");
    static readonly MS Receiver = (MS)RuntimeHelpers.GetUninitializedObject(typeof(MS));
    const int Gen = 773, BrainLock = 54525952;

    static double frame;
    static Level level = null!;
    static Game game = null!;
    static Hero hero = null!;
    static object gameClass = null!, constants = null!;
    static bool culled;
    static int checks, failed;
    static readonly List<(double At, string Cue)> wire = new();
    static readonly List<string> sounds = new();
    static readonly List<(double Due, Action Body, object Owner)> timers = new();
    static readonly List<Mob> actors = new();
    static readonly List<string> strange = new();
    static readonly Dictionary<string, int> runs = new();
    static Hook_Queen.hook_onDie? queenDies;

    static MethodInfo Method(Type type, string name) => type.GetMethod(name, Any) ?? throw new MissingMethodException(type.FullName, name);
    static object? Product(string name, params object?[] args)
    {
        try { return Method(typeof(MS), name).Invoke(Method(typeof(MS), name).IsStatic ? null : Receiver, args); }
        catch (TargetInvocationException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerException!);
            return null;
        }
    }
    static object Static(string name) => (typeof(MS).GetField(name, Any) ?? throw new MissingFieldException(name)).GetValue(null)!;
    static T Hook<T>(string name) where T : Delegate => Method(typeof(MS), name).CreateDelegate<T>(Receiver);
    static void Check(bool ok, string text)
    {
        checks++;
        if (!ok) failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + text);
    }
    static void Require(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); }
    static void Row(string name, Action body)
    {
        NullAccess.All.Clear(); strange.Clear();
        try
        {
            body();
            // The mod catches what goes wrong around a cue. An error of this fixture must not pass for a refusal.
            Require(strange.Count == 0, string.Join("; ", strange.Distinct().Take(4)));
            Check(true, name);
        }
        catch (Exception error) { Check(false, $"{name}: {error.GetBaseException().Message}"); if (error is not (InvalidOperationException or NullAccess)) Console.WriteLine(error); }
    }

    static void Fields(Type type, string names)
    {
        foreach (var name in names.Split(' '))
            foreach (var accessor in (type.GetProperty(name, Any) ?? throw new MissingMemberException(type.Name, name)).GetAccessors(true))
                Hooks.Patch(accessor, transpiler: new HarmonyMethod(typeof(Vm), nameof(Vm.FieldBody)));
    }
    static void Stub(Type type, string name, string prefix) => Hooks.Patch(Method(type, name), new HarmonyMethod(typeof(BossCueChecks), prefix));
    // The product calls the game. The virtual call goes to the bytecode of the object's own class.
    static void Route(Type type, string names)
    {
        foreach (var name in names.Split(' '))
        {
            var method = Method(type, name);
            var result = method.ReturnType;
            Hooks.Patch(method, new HarmonyMethod(typeof(BossCueChecks), result == typeof(void) ? nameof(ToVoid) : result == typeof(bool) ? nameof(ToBool) :
                result == typeof(double) ? nameof(ToDouble) : nameof(ToObject)));
        }
    }
    static object? ToGame(object self, object?[] args, MethodBase method) =>
        Vm.Virtual(self, method.Name, args.Select(a => a is dc.String text ? text.ToString() : a).ToArray());
    public static bool ToVoid(object __instance, object[] __args, MethodBase __originalMethod) { ToGame(__instance, __args, __originalMethod); return false; }
    public static bool ToBool(object __instance, object[] __args, MethodBase __originalMethod, ref bool __result) { __result = ToGame(__instance, __args, __originalMethod) is true; return false; }
    public static bool ToDouble(object __instance, object[] __args, MethodBase __originalMethod, ref double __result) { __result = Convert.ToDouble(ToGame(__instance, __args, __originalMethod)); return false; }
    public static bool ToObject(object __instance, object[] __args, MethodBase __originalMethod, ref object? __result)
    {
        var made = ToGame(__instance, __args, __originalMethod);
        __result = made is string text ? Vm.Text(text) : made is Vm.Closure or Vm.Thing or Vm.Value ? null : made;
        return false;
    }

    public static bool Skip() => false;
    public static bool No(ref bool __result) => __result = false;
    public static bool Yes(ref bool __result) { __result = true; return false; }
    public static bool Pointer(object __instance, ref nint __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    public static bool AsText(object __instance, ref string __result) { __result = Vm.Of(__instance).GetValueOrDefault("$text") as string ?? __instance.GetType().Name; return false; }
    public static bool Encode(string __0, ref dc.String __result) { __result = Vm.Text(__0); return false; }
    public static bool GetGameClass(ref object __result) { __result = gameClass; return false; }
    public static bool GetConstants(ref object __result) { __result = constants; return false; }
    public static bool Synced(Mob __0, ref bool __result) { __result = __0 != null && Vm.Of(__0).GetValueOrDefault("$local") is not true; return false; }
    public static bool SyncId(Mob __0, ref int __1, ref bool __result) { __1 = actors.IndexOf(__0) + 37; __result = __1 >= 37; return false; }
    public static bool Token(ref int __0, ref bool __result) { __0 = Gen; __result = true; return false; }
    public static bool Kind(Mob __0, ref string __result) { __result = __0.GetType().Name; return false; }
    public static bool Culled(ref bool __result) { __result = culled; return false; }
    public static bool Aim(Mob __0, int __2)
    {
        Vm.Of(__0)["aTarget"] = Vm.Of(__0)["nemesisTarget"] = hero;
        if (__0 is TimeKeeperBot && __2 != 0) Vm.Of(__0)["dir"] = __2;
        return false;
    }
    public static bool SameMob(Mob __0, ref Mob __result) { __result = __0; return false; }
    public static bool Charging(Mob __instance, ref object? __result)
    {
        // #7203: in her dash Kleio names the dash.
        __result = Flag(__instance, "dashPhase") ? Skill(__instance, "dashAtk") :
            Vm.List(Vm.Of(__instance)["oldSkills"]!).FirstOrDefault(s => Convert.ToDouble(Vm.Of(s!).GetValueOrDefault("chargeF")) > 0);
        return false;
    }
    public static bool HasSkill(Mob __instance, dc.String __0, ref bool __result) { __result = Skill(__instance, __0.ToString()) != null; return false; }
    public static bool GetSkill(Mob __instance, dc.String __0, ref object? __result) { __result = Skill(__instance, __0.ToString()); return false; }
    public static bool ChargeComplete(OldSkill __0)
    {
        try { Vm.Invoke(Vm.Of(__0)["dynOnChargeComplete"]); }
        catch (NullAccess) { }
        return false;
    }
    public static bool Replica(Hook_Mob.orig_fixedUpdate __0, Mob __1) { __0(__1); return false; }
    public static bool Interpolate(Mob __0)
    {
        if (((IDictionary)Static("clientMobTargets"))[__0] is { } state)
            Product("ApplyAuthoritativeLifeState", __0, state.GetType().GetField("Life", Any)?.GetValue(state) ?? state.GetType().GetProperty("Life", Any)!.GetValue(state),
                state.GetType().GetField("MaxLife", Any)?.GetValue(state) ?? state.GetType().GetProperty("MaxLife", Any)!.GetValue(state));
        return false;
    }
    public static bool HasGroup(ref bool __result) { __result = true; return false; }
    public static bool ManagerOf(Mob __0, ref AnimManager __result) { __result = Anim(__0); return false; }
    public static bool TopOf(AnimManager __0, ref AnimInstance __result) { __result = Clip(__0)!; return false; }
    public static bool Send(IReadOnlyList<NetNode.MobEventUpdate> __0)
    {
        foreach (var update in __0)
            foreach (var row in update.Events)
                if (row.StartsWith("attack|"))
                {
                    var fields = row.Split('|');
                    wire.Add((frame, Uri.UnescapeDataString(fields[1])));
                    directions.Add(int.Parse(fields[7]));
                }
        return false;
    }
    public static bool OnQueenDies(Hook_Queen.hook_onDie __0) { queenDies = __0; return false; }

    // ---- the game
    static OldSkill? Skill(Mob mob, string id) =>
        (OldSkill?)Vm.List(Vm.Of(mob)["oldSkills"]!).LastOrDefault(s => (string?)Vm.Of(s!).GetValueOrDefault("id") == id);
    static AnimManager Anim(Entity actor) => (AnimManager)Vm.Call("libs.heaps.slib.HSprite.get_anim", Vm.Of(actor)["spr"])!;
    static AnimInstance? Clip(AnimManager manager) => (AnimInstance?)Vm.List(Vm.Of(manager)["stack"]!).LastOrDefault();
    static string Group(Entity actor) => (string)Vm.Of(Vm.Of(actor)["spr"]!).GetValueOrDefault("groupName", "")!;
    static bool Holds(Entity actor, int key) => Vm.Map(Vm.Of(Vm.Of(actor)["cd"]!)["fastCheck"]!).ContainsKey(key);
    static bool Locked(Mob mob) => (bool)Vm.Virtual(mob, "aiLocked")!;
    static void Ran(string what) => runs[what] = runs.GetValueOrDefault(what) + 1;
    static int Times(string what) => runs.GetValueOrDefault(what);

    static T Actor<T>(string type = "") where T : Entity
    {
        var actor = Vm.New<T>();
        var row = Vm.Of(actor);
        var cooldown = Vm.New<Cooldown>();
        Vm.Of(cooldown)["fastCheck"] = Vm.New<IntMap>();
        Vm.Of(cooldown)["cdList"] = Vm.Array_();
        var sprite = Vm.New<HSprite>();
        Vm.Of(sprite)["groupName"] = "idle";
        foreach (var (name, value) in new (string, object?)[]
        {
            ("_level", level), ("life", 1000), ("maxLife", 1000), ("dir", 1), ("cd", cooldown), ("spr", sprite), ("visible", true), ("isOnScreen", true), ("hasGravity", true),
            ("sprAlpha", 1d), ("initDone", true), ("type", type), ("hei", 48d), ("cx", 20), ("cy", 10), ("xr", .5), ("yr", 1d),
            ("affects", Vm.Array_(Enumerable.Range(0, 200).Select(_ => (object?)Vm.Array_()).ToArray()))
        }) row[name] = value;
        return actor;
    }
    static T Enemy<T>(string initSkills, int bossLevel = 1) where T : Mob
    {
        var mob = Actor<T>(typeof(T).Name);
        var row = Vm.Of(mob);
        if (mob is TimeKeeperBot) row["radius"] = 16.32; // #7486, before #7489 builds the dash hitbox
        row["oldSkills"] = Vm.Array_();
        row["skills"] = Vm.Array_();
        row["_infos"] = new Vm.Thing { Type = "infos" };
        Vm.Of(row["_infos"]!)["skill"] = Vm.Array_();
        row["bossLevel"] = bossLevel;
        row["ready"] = true;
        row["_team"] = Vm.Of(level)["teamMob"] ??= Vm.Make(level, "teamMob");
        row["move"] = Vm.New("tool.mv.MobWalk");
        row["aTarget"] = row["nemesisTarget"] = hero;
        actors.Add(mob);
        Vm.Run(Vm.Id(initSkills), 0, int.MaxValue, mob);
        return mob;
    }
    // v35 data.cdb, mob.skill (seconds, seconds, frames). Different enemies share skill names.
    static readonly Dictionary<(string, string), (double Charge, double Cooldown, int Hit)> TimesBySkill = new()
    {
        [("TimeKeeperBot", "dash")] = (.9, 0, 20),
        [("TimeKeeperBot", "smokeBomb")] = (.8, 0, 0),
        [("Pitcher", "throw")] = (.5, 1.5, 3),
        [("Pitcher", "grabHardy")] = (20, 2, 0),
        [("Pitcher", "throwHardy")] = (.25, 0, 4),
        [("Pitcher", "throwRock")] = (1, 2, 8),
        [("TimeKeeper", "front")] = (.5, 1, 14),
        [("TimeKeeper", "dash")] = (.6, 5, 20),
        [("TimeKeeper", "hook")] = (.5, 6, 10),
        [("TimeKeeper", "swordRain")] = (1, 3, 24),
        [("TimeKeeper", "levelUpRadius")] = (1, 0, 24),
        [("TimeKeeper", "shuriken")] = (.4, 2, 10),
        [("TimeKeeper", "smokeBomb")] = (.25, 2, 0),
        [("TimeKeeper", "bigFront")] = (1, 0, 14),
        [("AmazonBrutal", "atkA")] = (.4, .2, 6),
        [("AmazonBrutal", "atkB")] = (.3, .3, 5),
        [("AmazonBrutal", "atkC")] = (.4, .2, 6),
        [("AmazonBrutal", "teleport")] = (.3, 0, 0),
        [("AmazonBrutal", "dashAtk")] = (.4, .2, 2),
        [("AmazonBrutal", "teleportJump")] = (.15, 0, 0),
        [("Queen", "ccQuickHigh")] = (.5, 1, 2),
        [("Queen", "ccQuickLow")] = (.5, 1, 2),
        [("Queen", "ccQuickFull")] = (.5, 1, 2),
        [("Queen", "ccStrongOvershield")] = (.75, 3, 14),
        [("Queen", "ccStrongComboA")] = (.75, 3, 1),
        [("Queen", "ccStrongComboB")] = (.15, 3, 1),
        [("Queen", "grabHero")] = (.75, 3, 1),
        [("Queen", "throwHero")] = (1, 0, 10),
        [("Queen", "lungeAttack")] = (.75, 3, 0),
        [("Queen", "firewave")] = (.75, 3, 1),
        [("Queen", "shockWave")] = (.5, 3, 1),
        [("Queen", "taunt")] = (.6, 1, 1),
        [("Queen", "gapCloser")] = (0, 0, 0),
        [("Queen", "swap")] = (0, 0, 0),
        [("Queen", "splitScreenTest")] = (.75, 1.5, 0),
        [("Queen", "removeRoot")] = (1, 10, 1),
        [("Queen", "backDash")] = (0, 1, 0),
        [("Queen", "parry")] = (1.5, 3, 0),
        [("Queen", "parryCounterAtk")] = (.467, 1, 0),
        [("Queen", "repelBullets")] = (1.5, 30, 13),
        [("Queen", "dispelAOE")] = (.667, 15, 1),
        [("Queen", "destroyTurret")] = (1.2, 12, 0),
        [("Queen", "disableGrenade")] = (1, 15, 9),
        [("Queen", "killPet")] = (2.5, 15, 28),
        [("Queen", "stompAnswer")] = (.23, 30, 0),
        [("Queen", "fallTp")] = (0, 1, 0),
        [("Death", "scytheCombo")] = (2.2, 10, 1),
        [("Death", "bigScytheAtkDown")] = (2, 6, 7),
        [("Death", "bigScytheAtkUp")] = (.8, 0, 7),
        [("Death", "scytheThrow")] = (2, 8, 8),
        [("Death", "soulShot")] = (1.2, 4, 6),
        [("Death", "soulBlast")] = (.7, 1.5, 4),
        [("Death", "soulUltimate")] = (7, 0, 138)
    };
    static object? Info(object?[] a)
    {
        var known = Vm.List(Vm.Of(Vm.Of(a[0]!)["_infos"]!)["skill"]!);
        var id = (string)a[1]!;
        if (known.FirstOrDefault(i => (string?)Vm.Of(i!)["id"] == id) is { } old) return old;
        var info = new Vm.Thing { Type = "skill" };
        var row = Vm.Of(info);
        var times = TimesBySkill[(a[0]!.GetType().Name, id)];
        row["id"] = id; row["charge"] = times.Charge; row["coolDown"] = times.Cooldown; row["hitFrame"] = times.Hit;
        var props = row["props"] = new Vm.Thing { Type = "props" };
        if (a[0] is TimeKeeperBot)
        {
            row["radius"] = id == "dash" ? 2d : 30d;
            if (id == "dash") { row["power"] = 11; Vm.Of(props)["speed"] = 5d; Vm.Of(props)["distance"] = 15d; }
        }
        known.Add(info);
        return info;
    }

    static void Install(string bytecode)
    {
        using (var file = File.OpenRead(bytecode)) Vm.Load(HlCode.FromStream(file));
        InstallNative();
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (e.Exception is NullAccess or TargetInvocationException) return;
            var at = new System.Diagnostics.StackTrace().GetFrames().Select(f => f.GetMethod()).Where(m => m != null && m.DeclaringType?.Namespace?.StartsWith("HaxeProxy") != true &&
                m.DeclaringType?.Namespace?.StartsWith("System") != true && m.DeclaringType != typeof(BossCueChecks)).Take(3).Select(m => (m!.DeclaringType?.Name ?? "") + "." + m.Name);
            strange.Add($"{e.Exception.GetType().Name} in {string.Join(" < ", at)}");
        };
        var entity = typeof(Entity);
        Fields(entity, "_level life maxLife destroyed initDone onDieDone __uid spr dir cx cy xr yr visible isOnScreen isOutOfGame onScreenRecent hasGravity sprAlpha cd dx dy bdx bdy _team collisionMode");
        Fields(typeof(Mob), "type aTarget nemesisTarget queuedOldSkill queuedSkill elite");
        Fields(typeof(Boss), "bossLevel ready");
        Fields(typeof(TimeKeeper), "curDashAttk isDashing");
        Fields(typeof(TimeKeeperBot), "smokebombDest dashCount smokebomb");
        Fields(typeof(dc.tool.CPoint), "cx cy");
        Fields(typeof(Pitcher), "tHardy");
        Fields(typeof(Queen), "grabbedHero throwHeroSkill");
        Fields(typeof(Death), "isChokingHero soulLevel");
        Fields(typeof(AmazonBase), "spinning");
        Fields(typeof(Hero), "heroHead");
        Fields(typeof(dc.tool.HeroHead), "cineHeadMode");
        Fields(typeof(OldSkill), "id owner chargeF chargeMaxF chargeMul coolDownF attackAnimDone");
        Fields(typeof(dc.libs.Process), "ftime destroyed paused");
        Fields(typeof(Level), "game map boss viewport fx teamMob");
        Fields(typeof(dc.Viewport), "tracked");
        Fields(typeof(Game), "curCine hud curLevel");
        Fields(typeof(dc.GameCinematic), "cm");
        Fields(typeof(dc.libs.misc.Cinematic), "queues");
        Fields(typeof(FakeHeroDeath), "hero queen recoveringHero container gameOverScreen");
        Fields(Cooldowns("fastCheck"), "fastCheck");
        Fields(Cooldowns("cdList"), "cdList");
        Fields(typeof(dc.tool._Cooldown.CdInst).GetProperty("frames", Any)!.DeclaringType!, "frames");
        Fields(typeof(ArrayBase), "length");
        Fields(typeof(HSprite), "groupName");
        Fields(typeof(AnimInstance), "group speed reverse plays");
        Fields(typeof(AnimManager), "stack");

        gameClass = RuntimeHelpers.GetUninitializedObject(typeof(Game).GetProperty("Class", Any)!.PropertyType);
        constants = RuntimeHelpers.GetUninitializedObject(typeof(dc.Const).GetProperty("Class", Any)!.PropertyType);
        Stub(typeof(Game), "get_Class", nameof(GetGameClass));
        Stub(typeof(dc.Const), "get_Class", nameof(GetConstants));
        Fields(gameClass.GetType(), "ME");
        Fields(constants.GetType(), "DP_ROOM_MAIN");
        Vm.SetGlobal("pr.$Game", gameClass);
        Vm.SetGlobal("$Const", constants);
        Vm.Of(constants)["DP_ROOM_MAIN"] = 5;

        Stub(typeof(HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        Hooks.Patch(AccessTools.Method(typeof(HaxeProxyBase), "ToString", Type.EmptyTypes), new HarmonyMethod(typeof(BossCueChecks), nameof(AsText)));
        Stub(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(Encode));
        Stub(typeof(Mob), "getChargingOldSkill", nameof(Charging));
        Stub(typeof(AmazonBrutal), "getChargingOldSkill", nameof(Charging));
        Stub(typeof(AmazonBase), "inBossRoom", nameof(Yes));
        Stub(typeof(ModEntry), "IsEntityDownedForCombat", nameof(Skip));
        Stub(typeof(Mob), "getChargingNewSkill", nameof(Skip));
        Stub(typeof(Mob), "hasOldSkill", nameof(HasSkill));
        Stub(typeof(Mob), "getOldSkill", nameof(GetSkill));
        foreach (var type in new[] { typeof(Mob), typeof(Queen), typeof(Death) })
            foreach (var name in new[] { "lockAiS", "unlockAi", "aiLocked", "interruptSkills" })
                if (type.GetMethod(name, Any | BindingFlags.DeclaredOnly) != null) Route(type, name);
        foreach (var type in new[] { typeof(OldSkill), typeof(OldMobSkill) })
            foreach (var name in new[] { "prepare", "execute", "resetCharge", "resetCoolDown", "interrupt", "prepareOnOwnerTarget" })
                if (type.GetMethod(name, Any | BindingFlags.DeclaredOnly) != null) Route(type, name);
        Route(typeof(Queen), "releaseGrabbedHero");
        Route(typeof(Death), "resetSoulLevel");
        Route(typeof(Hero), "heal");
        Route(entity, "removeAllAffects setDepth");
        foreach (var type in new[] { typeof(Hero), typeof(Mob), typeof(Queen) })
            foreach (var name in new[] { "removeAllAffects", "setDepth" })
                if (type.GetMethod(name, Any | BindingFlags.DeclaredOnly) != null) Route(type, name);
        Route(typeof(HSprite), "get_anim");
        Route(typeof(AnimManager), "play loop unsuspend stopWithStateAnims");
        Route(typeof(dc.libs.misc.Cinematic), "destroy skip signal update");
        Route(typeof(dc.GameCinematic), "onExit");
        Route(typeof(dc.libs.Process), "destroy disposeImmediately");
        Route(typeof(Hero), "cancelSkillControlLock unlockControls");
        Stub(typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI), "PushSystemMessage", nameof(Skip));
        Stub(typeof(LobbySession).Assembly.GetType("TwinCells.UI.GameLanguage", true)!, "IsRussian", nameof(No));
        Stub(typeof(ModEntry), "EnsureHeroVisibilityAfterRoomChange", nameof(Skip));
        Route(typeof(FakeHeroDeath), "restartMusic");
        Route(typeof(dc.ui.HUD), "show");
        Route(typeof(dc.Viewport), "track");
        Route(typeof(dc.light.TopFx).GetMethod("remove", Any)!.DeclaringType!, "remove");
        Route(typeof(ArrayObj), "getDyn remove");
        Route(typeof(IntMap), "exists get remove");
        foreach (var constructor in typeof(dc.CollisionMode.Normal).GetConstructors(Any)) Hooks.Patch(constructor, new HarmonyMethod(typeof(BossCueChecks), nameof(Skip)));

        var ms = typeof(MS);
        Stub(ms, "IsSyncMob", nameof(Synced));
        Stub(ms, "TryGetMobSyncId", nameof(SyncId));
        Stub(ms, "TryGetCurrentLevelIdentityToken", nameof(Token));
        Stub(ms, "BuildMobStateTypeSignature", nameof(Kind));
        Stub(ms, "IsMobCulledLocally", nameof(Culled));
        Stub(ms, "TrySetClientMobAttackTarget", nameof(Aim));
        Stub(ms, "TryResolveClientExecuteTargetEntity", nameof(Yes));
        Stub(ms, "TryInvokeOldSkillChargeComplete", nameof(ChargeComplete));
        Stub(ms, "KnownReplica", nameof(SameMob));
        Stub(ms, "RegisteredReplica", nameof(SameMob));
        Stub(ms, "RunReplicaStep", nameof(Replica));
        Stub(ms, "ApplyInterpolatedState", nameof(Interpolate));
        Stub(ms, "SpriteHasAnimGroup", nameof(HasGroup));
        Stub(ms, "GetMobAnimManager", nameof(ManagerOf));
        Stub(ms, "GetTopAnimInstance", nameof(TopOf));
        foreach (var name in new[] { "TryWakeMobForForcedSimulation", "EnqueueHostMobDirtyLocked", "ClearDrawOffset", "EnsureMobTracked", "TryRepairClientMobAttackTarget",
            "ResolveMobAttackTargetEntity", "ResolveHostTargetUserId" }) Stub(ms, name, nameof(Skip));
        Stub(typeof(NetNode), "SendMobEvents", nameof(Send));
        InstallDeaths();
    }
    static Type Cooldowns(string name) => typeof(Cooldown).GetProperty(name, Any)!.DeclaringType!;

    // The product hooks the deaths of all bosses in one method. Only the Queen's is run here.
    static void InstallDeaths()
    {
        var install = Method(typeof(MS), "InstallStoryDeathHooks");
        foreach (var add in PatchProcessor.GetOriginalInstructions(install).Select(i => i.operand).OfType<MethodInfo>().Where(m => m.Name.StartsWith("add_")).Distinct())
            Hooks.Patch(add, new HarmonyMethod(typeof(BossCueChecks), add.DeclaringType == typeof(Hook_Queen) ? nameof(OnQueenDies) : nameof(Skip)));
        Stub(typeof(MS), "ClientDeathAuthorized", nameof(Yes));
        install.Invoke(null, null);
    }
    static void InstallNative()
    {
        Vm.Defaults["tmod"] = 1d; Vm.Defaults["baseFps"] = 60d; Vm.Defaults["hasGravity"] = true; Vm.Defaults["speed"] = 1d; Vm.Defaults["cooldownSpeedMul"] = 1d;
        // What the constructors leave empty, by the scan of all enemy classes, and what the game tests before it uses it.
        foreach (var name in new[] { "smokebombDest", "tHardy", "grabbedHero", "targetWallPos", "curJump", "delayedVolte", "curCine", "overlap", "onDirChange", "onSkip", "cb",
            "parent", "onAllComplete", "curQueue", "gameOverScreen", "timeText", "skipTip", "dashPhase", "onWall", "dynOnChargeStart", "dynOnCharging", "dynOnChargeComplete",
            "dynOnExecute", "dynOnCoolDownComplete", "dynOnAttackAnim", "dynOnFxFrame", "dynOnInterrupt", "dynHasCooldown", "onSetCooldown", "canUse", "canUseOn",
            "getSameSkillLockDuration", "dynOnBeforePrepare", "dynNeedFacing", "dynOnAnnounce", "dynOnChargingArea", "dynOnTouchEntity", "dynOnTouchOtherMobs" }) Vm.Empty.Add(name);
        foreach (var name in Vm.Names)
            if (name.StartsWith("tool.skill.OldSkill.") || name.StartsWith("tool.skill.OldMobSkill.") || name.StartsWith("libs.misc.Cinematic.") || name.StartsWith("cine.FakeHeroDeath.") ||
                name.StartsWith("en.") && (name.EndsWith(".lockAiS") || name.EndsWith(".unlockAi") || name.EndsWith(".aiLocked") || name.EndsWith(".interruptSkills"))) Vm.Native.Add(Vm.Id(name));
        foreach (var id in new[] { 1623, 4978, 1023, 1024, 1033, 1912, 7452, 7455, 7441, 8712, 8696, 10738, 4382, 4393, 4407, 2427 }) Vm.Native.Add(id);
        foreach (var name in new[] { "getTouchingAreaFor", "executeOnArea", "announce", "hasSanctuaryProtection", "update" }) Vm.Native.Remove(Vm.Id("tool.skill.OldMobSkill." + name));
        foreach (var name in new[] { "playSfx", "playChargeSfx", "playReleaseSfx", "playHitSfx", "playCustomSfx", "useSoundsFromMob", "getCastSpeed", "getCooldownSpeed" })
            Vm.Native.Remove(Vm.Id("tool.skill.OldSkill." + name));

        // Containers.
        Vm.Model("std:alloc_array", a => Enumerable.Repeat((object?)null, Convert.ToInt32(a[1])).ToList());
        Vm.Model("std:alloc_bytes", a => Enumerable.Repeat((object?)0, Convert.ToInt32(a[0])).ToList());
        Func<object?[], object?> Wrap(string type) => a =>
        {
            var made = Vm.New(type);
            Vm.List(made).AddRange(a.Length > 1 ? ((List<object?>)a[0]!).Take(Convert.ToInt32(a[1])) : (List<object?>)a[0]!);
            return made;
        };
        Vm.Modelled[6000] = Wrap("hl.types.ArrayObj");
        foreach (var (name, type) in new[] { ("allocF64", "hl.types.ArrayBytes_Float"), ("allocI32", "hl.types.ArrayBytes_Int") })
            Vm.Model("hl.types.$ArrayBase." + name, Wrap(type));
        foreach (var type in new[] { "ArrayObj", "ArrayBytes_Int", "ArrayBytes_Float" })
            Vm.Model("hl.types." + type + ".__expand", a => { while (Vm.List(a[0]!).Count <= Convert.ToInt32(a[1])) Vm.List(a[0]!).Add(type == "ArrayObj" ? null : 0); return null; });
        Vm.Model("hl.types.ArrayObj.push", a => { Vm.List(a[0]!).Add(a[1]); return Vm.List(a[0]!).Count; });
        Vm.Model("hl.types.ArrayObj.pushDyn", a => { Vm.List(a[0]!).Add(a[1]); return Vm.List(a[0]!).Count; });
        Vm.Model("hl.types.ArrayObj.getDyn", a => Convert.ToInt32(a[1]) < Vm.List(a[0]!).Count ? Vm.List(a[0]!)[Convert.ToInt32(a[1])] : null);
        Vm.Model("hl.types.ArrayObj.remove", a => Vm.List(a[0]!).Remove(a[1]));
        Vm.Model("hl.types.ArrayObj.splice", a =>
        {
            var from = Vm.List(a[0]!);
            int at = Convert.ToInt32(a[1]), count = Math.Min(Convert.ToInt32(a[2]), from.Count - at);
            var cut = Vm.Array_(from.GetRange(at, count).ToArray());
            from.RemoveRange(at, count);
            return cut;
        });
        Vm.Model("haxe.ds.IntMap.get", a => Vm.Map(a[0]!).GetValueOrDefault(Convert.ToInt32(a[1])) ?? (ReferenceEquals(a[0], Vm.Of(level).GetValueOrDefault("entitiesByClass")) ? Vm.Array_() : null));
        Vm.Model("haxe.ds.IntMap.exists", a => Vm.Map(a[0]!).ContainsKey(Convert.ToInt32(a[1])));
        Vm.Model("haxe.ds.IntMap.set", a => Vm.Map(a[0]!)[Convert.ToInt32(a[1])] = a[2]);
        Vm.Model("haxe.ds.IntMap.remove", a => Vm.Map(a[0]!).Remove(Convert.ToInt32(a[1])));
        Vm.Model("haxe.ds.StringMap.get", a => Vm.Map(a[0]!).GetValueOrDefault((string)a[1]!));
        Vm.Model("haxe.ds.StringMap.exists", a => Vm.Map(a[0]!).ContainsKey((string)a[1]!));
        Vm.Model("haxe.ds.StringMap.set", a => Vm.Map(a[0]!)[(string)a[1]!] = a[2]);
        Vm.Model("haxe.ds.StringMap.remove", a => Vm.Map(a[0]!).Remove((string)a[1]!));

        // Numbers and types.
        Vm.Model("std:math_ffloor", a => Math.Floor((double)a[0]!));
        Vm.Model("std:math_fceil", a => Math.Ceiling((double)a[0]!));
        Vm.Model("std:math_ceil", a => (int)Math.Ceiling((double)a[0]!));
        Vm.Model("std:math_sqrt", a => Math.Sqrt((double)a[0]!));
        Vm.Model("std:math_abs", a => Math.Abs((double)a[0]!));
        Vm.Model("std:math_cos", a => Math.Cos((double)a[0]!));
        Vm.Model("std:math_sin", a => Math.Sin((double)a[0]!));
        Vm.Model("$Std.is", a => Vm.Is(a[0], Vm.TypeOf(a[1]!).Replace("$", "")));
        Vm.Model("libs.Process.secToFrames", a => Convert.ToDouble(a[1]) * 60);
        Vm.Model("tool.skill.OldSkill.getCastSpeed", _ => 1d);
        Vm.Model("tool.skill.OldSkill.getCooldownSpeed", _ => 1d);
        Vm.Model("en.Mob.getOldSkillInfos", Info);
        Vm.Model("pr.Game.hasCinematic", a => Vm.Of(game).GetValueOrDefault("curCine") != null);
        Vm.Model("en.Mob.get_mvWalk", a => Vm.Of(a[0]!)["move"]);
        Vm.Model("en.mob.Boss.isReady", a => true);
        Vm.Model("tool.skill.OldMobSkill.getTouchingAreaFor", _ => new Vm.Thing { Type = "area" });

        Vm.Model("libs.Process.destroy", a => { Vm.Of(a[0]!)["destroyed"] = true; return null; });
        Vm.Model("libs.Process.disposeImmediately", a => { Dispose(a[0]!); return null; });

        // The mod's hooks.
        var prepare = Hook<Func<Hook_OldSkill.orig_prepare, OldSkill, int?, bool>>("Hook_OldSkill_prepare");
        var execute = Hook<Action<Hook_OldSkill.orig_execute, OldSkill, double?>>("Hook_OldSkill_execute");
        var executeMob = Hook<Action<Hook_OldMobSkill.orig_execute, OldMobSkill, double?>>("Hook_OldMobSkill_execute");
        var aimed = Hook<Func<Hook_OldMobSkill.orig_prepareOnOwnerTarget, OldMobSkill, bool?, int?, bool>>("Hook_OldMobSkill_prepareOnOwnerTarget");
        Vm.Modelled[1504] = a => prepare((self, data) => Vm.Run(1504, 0, int.MaxValue, self, data) is true, (OldSkill)a[0]!, a[1] as int?);
        Vm.Modelled[1505] = a =>
        {
            execute((self, ratio) =>
            {
                Vm.Run(1505, 0, int.MaxValue, self, ratio);
                Ran(((OldSkill)a[0]!).id.ToString());
            }, (OldSkill)a[0]!, a[1] as double?);
            return null;
        };
        Vm.Modelled[4962] = a => { executeMob((self, ratio) => Vm.Run(4962, 0, int.MaxValue, self, ratio), (OldMobSkill)a[0]!, a[1] as double?); return null; };
        Vm.Modelled[4959] = a => aimed((self, data, e) => Vm.Run(4959, 0, int.MaxValue, self, data, e) is true, (OldMobSkill)a[0]!, a[1] as bool?, a[2] as int?);

        // Clips. How long each one is stands in the atlas; here a clip takes a second.
        Vm.Model("libs.heaps.slib.HSprite.get_anim", a =>
        {
            var sprite = a[0] ?? throw new NullAccess(".get_anim");
            if (Vm.Of(sprite).TryGetValue("$anim", out var known)) return known;
            var made = Vm.New<AnimManager>();
            Vm.Of(made)["spr"] = sprite;
            Vm.Of(made)["stack"] = Vm.Array_();
            return Vm.Of(sprite)["$anim"] = made;
        });
        object Stop(object manager)
        {
            Vm.List(Vm.Of(manager)["stack"]!).Clear();
            Vm.Of(Vm.Of(manager)["spr"]!)["groupName"] = "idle";
            return manager;
        }
        object? Top(object?[] a, string name, object? value) { if (Clip((AnimManager)a[0]!) is { } top) Vm.Of(top)[name] = value; return a[0]; }
        Vm.Model("libs.heaps.slib.AnimManager.play", a =>
        {
            Stop(a[0]!); // the callbacks of the clip before go with it (#1182, #1197)
            var clip = Vm.New<AnimInstance>();
            var row = Vm.Of(clip);
            row["group"] = Vm.Of(Vm.Of(a[0]!)["spr"]!)["groupName"] = a[1]; row["speed"] = 1d; row["plays"] = 1; row["$left"] = 60d;
            Vm.List(Vm.Of(a[0]!)["stack"]!).Add(clip);
            return a[0];
        });
        Vm.Model("libs.heaps.slib.AnimManager.setPlayRatio", a => Top(a, "$left", 60 * (1 - (double)a[1]!)));
        Vm.Model("libs.heaps.slib.AnimManager.onEnd", a => Top(a, "$end", a[1]));
        Vm.Model("libs.heaps.slib.AnimManager.loop", a => { Top(a, "plays", 999999); return Top(a, "$loop", true); });
        Vm.Model("libs.heaps.slib.AnimManager.stopOnLastFrame", a => Top(a, "$stay", true));
        Vm.Model("libs.heaps.slib.AnimManager.stopWithStateAnims", a => Stop(a[0]!));
        Vm.Model("libs.heaps.slib.AnimManager.stopWithoutStateAnims", a => Stop(a[0]!));
        Vm.Model("libs.heaps.slib.AnimManager.suspend", a => { Vm.Of(a[0]!)["suspended"] = true; return null; });
        Vm.Model("libs.heaps.slib.AnimManager.unsuspend", a => { Vm.Of(a[0]!)["suspended"] = false; return null; });
        Vm.Model("libs.heaps.slib.AnimManager.getDurationF", _ => 60d);

        // Timers and flights.
        Vm.Model("libs.Delayer.addS", a => { timers.Add((frame + (double)a[3]! * 60, () => Vm.Invoke(a[2]), a[0]!)); return null; });
        Vm.Model("libs.misc.Tweenie.create_", a =>
        {
            var tween = Vm.New("libs.misc.Tween");
            Vm.Of(tween)["onEnd"] = null;
            timers.Add((frame + (double)a[6]! * .06, () => { if (Vm.Of(tween)["onEnd"] is { } end) Vm.Invoke(end); }, a[0]!));
            return tween;
        });
        Vm.Model("tool.mv.MvWalk.hJump", a =>
        {
            Vm.Of(a[0]!)["curJump"] = new Vm.Thing { Type = "jump" };
            timers.Add((frame + 18, () => Vm.Of(a[0]!)["curJump"] = null, a[0]!));
            return null;
        });

        // The mushroom flies for 40 frames. #4692 calls its trigger from the grenade's own step, where nothing catches an error.
        Vm.Modelled[22891] = a =>
        {
            Vm.Of(a[0]!)["tHardy"] = a[2];
            timers.Add((frame + 40, () =>
            {
                Vm.Run(22897, 0, int.MaxValue, new Vm.Value { Args = new[] { a[1], a[0] } });
                Ran("mushroom lands");
            }, a[0]!));
            return null;
        };

        // Sound and harm.
        Vm.Model("tool.skill.OldSkill.playReleaseSfx", a => { sounds.Add("release " + Vm.Of(a[0]!)["id"]); return null; });
        Vm.Model("tool.skill.OldSkill.playChargeSfx", a => { sounds.Add("charge " + Vm.Of(a[0]!)["id"]); return null; });
        Vm.Model("tool.atk.$AttackUtils.createFromMob", a =>
        {
            var attack = Vm.New("tool.atk.AttackData");
            Vm.Of(attack)["baseDmg"] = a[1];
            return attack;
        });
        Vm.Model("tool.atk.$AttackUtils.hit", a =>
        {
            Vm.Of(a[1]!)["life"] = Convert.ToInt32(Vm.Of(a[1]!)["life"]) - Convert.ToInt32(Vm.Of(a[0]!)["baseDmg"]);
            return null;
        });
        Vm.Model("Entity.getDamageReduction", _ => 1d);
        Vm.Model("tool.Inventory.getDamageReduction", _ => 1d);
        Vm.Model("en.Hero.heal", a => { Vm.Of(a[0]!)["life"] = Math.Min(1000, Convert.ToInt32(Vm.Of(a[0]!)["life"]) + Convert.ToInt32(a[1])); return null; });
        Vm.Model("en.Hero.setAffectS", a => { Vm.List(Vm.List(Vm.Of(a[0]!)["affects"]!)[Convert.ToInt32(a[1])]!).Add("held"); return null; });
        Vm.Model("Entity.removeAllAffects", a => { Vm.List(Vm.List(Vm.Of(a[0]!)["affects"]!)[Convert.ToInt32(a[1])]!).Clear(); return null; });
        Vm.Model("en.Hero.kill", a => { Vm.Of(a[0]!)["life"] = 0; Ran("hero falls"); return null; });
    }

    // Boot.update of one 60th of a second.
    static void Cool(Entity actor)
    {
        var holds = Vm.Of(actor)["cd"]!;
        foreach (var (key, hold) in Vm.Map(Vm.Of(holds)["fastCheck"]!).ToArray())
        {
            double left = Convert.ToDouble(Vm.Of(hold!)["frames"]) - 1;
            Vm.Of(hold!)["frames"] = left;
            if (left > 0) continue;
            Vm.Map(Vm.Of(holds)["fastCheck"]!).Remove(key);
            Vm.List(Vm.Of(holds)["cdList"]!).Remove(hold);
            if (actor is TimeKeeper && (int)key == 1763704832) Vm.Run(7460, 0, int.MaxValue, actor, "stopLU", 0);
        }
    }
    static void Play(Entity actor)
    {
        var manager = Anim(actor);
        if (Vm.Of(manager).GetValueOrDefault("suspended") is true || Clip(manager) is not { } clip) return;
        var row = Vm.Of(clip);
        if (row.GetValueOrDefault("$over") is true) return;
        double left = (double)row["$left"]! - Convert.ToDouble(row["speed"]);
        row["$left"] = left;
        if (left > 0) return;
        if (row.GetValueOrDefault("$loop") is true) { row["$left"] = 60d; return; }
        row["$over"] = true; row["plays"] = 0;
        if (row.GetValueOrDefault("$stay") is not true) Vm.Call("libs.heaps.slib.AnimManager.stopWithStateAnims", manager);
        if (row.GetValueOrDefault("$end") is { } end) Vm.Invoke(end);
    }
    static readonly Dictionary<Mob, int> thoughts = new();
    // The mod's receive comes first, then the enemies, then the scene. A fixed step takes two frames.
    static void Tick(Action? network = null, Action? scene = null)
    {
        frame++;
        Vm.Of(level)["ftime"] = frame;
        network?.Invoke();
        // How the host picks a target is not asked here.
        foreach (var mob in actors) if (Role == NetRole.Client) Product("Hook_Mob_preUpdate", (Hook_Mob.orig_preUpdate)(_ => { }), mob);
        foreach (var mob in actors)
            foreach (var skill in Vm.List(Vm.Of(mob)["oldSkills"]!).ToArray()) Vm.Run(1527, 0, int.MaxValue, skill); // OldSkill.update
        if ((int)frame % 2 == 0)
            foreach (var mob in actors)
            {
                if (mob is TimeKeeperBot && tower != null) { Vm.Run(7496, 0, int.MaxValue, mob); continue; }
                if (Role == NetRole.Client) Product("Hook_Mob_fixedupdate", (Hook_Mob.orig_fixedUpdate)(self =>
                {
                    if (!Locked(self)) thoughts[self] = thoughts.GetValueOrDefault(self) + 1; // #1130 asks this and runs the brain
                }), mob);
                if (mob is TimeKeeper) Vm.Run(7468, 10, 44, mob); // behind Boss.fixedUpdate, the end of a dash
                if (mob is Queen) Vm.Run(8790, 122, 136, mob);    // lets go of a player whom she no longer throws
                if (mob is AmazonBrutal) Vm.Run(7210, 0, int.MaxValue, mob); // lands if she knows her wall
            }
        foreach (var mob in actors) if (Role == NetRole.Client) Product("ApplyClientAnimationStateBeforeUpdate", mob);
        foreach (var actor in actors.Cast<Entity>().Append(hero)) { Cool(actor); Play(actor); }
        foreach (var timer in timers.Where(t => t.Due <= frame).ToArray())
            if (timers.Remove(timer)) timer.Body();
        scene?.Invoke();
    }
    static void Pass(int frames) { for (; frames > 0; frames--) Tick(); }

    static NetRole Role;
    static void Seat(NetRole role)
    {
        Role = role;
        Product("ResetMobTrackingStateLocked");
        ((IDictionary)Static("s_missedTells")).Clear();
        ((HashSet<string>)Static("s_poisonedOldSkillReplays")).Clear();
        var node = (NetNode)RuntimeHelpers.GetUninitializedObject(typeof(NetNode));
        void Set(string field, object value) => AccessTools.Field(typeof(NetNode), field).SetValue(node, value);
        Set("_role", role); Set("_sync", new object()); Set("ID", role == NetRole.Host ? 1 : 2);
        Set("_useSteamTransport", true); Set("_cts", new CancellationTokenSource());
        AccessTools.Property(typeof(LobbySession), "NetRef").SetValue(null, node);
        actors.Clear(); timers.Clear(); sounds.Clear(); wire.Clear(); directions.Clear(); runs.Clear(); thoughts.Clear();
        tower = null;
        culled = false;
        frame = 1000;
        level = Vm.New<Level>();
        game = Vm.New<Game>();
        Vm.Of(gameClass)["ME"] = game;
        Vm.Of(level)["ftime"] = frame;
        Vm.Of(level)["entities"] = Vm.Array_();
        Vm.Of(level)["teamMob"] = null;
        Vm.Of(level)["entitiesByClass"] = Vm.New<IntMap>();
        Vm.Of(game)["curLevel"] = level;
        Vm.Of(level)["game"] = game;
        hero = ModEntry.me = Actor<Hero>();
        Vm.Of(game)["hero"] = hero;
        Vm.Of(hero)["heroHead"] = Vm.New<dc.tool.HeroHead>();
        ((FieldInfo)typeof(MS).GetField("currentLevel", Any)!).SetValue(null, level);
        ((FieldInfo)typeof(MS).GetField("s_levelIdentityToken", Any)!).SetValue(null, Gen);
        ((FieldInfo)typeof(MS).GetField("s_levelIdentityReady", Any)!).SetValue(null, true);
    }
    static void Cue(Mob mob, string cue, int dir = 1) => Product("ReplayReceivedAttack", mob, new NetNode.MobAttack(actors.IndexOf(mob) + 37, cue, false, null, 492, 264, 1, dir,
        type: mob.GetType().Name, generation: Gen));
}
