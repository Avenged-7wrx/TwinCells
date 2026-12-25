using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using dc.en;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.tool.atk;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using HarmonyLib;
using Mono.Cecil;
using Sync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// Exercise the compiled receive and lethal-hit branches with inert proxies. Substitute
// the native heap, damage/skill endpoints and identity lookup at their call boundaries.
public static partial class BossCombatReplayChecks
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Harmony Hooks = new("TwinCells.Offline.BossCombatReplay");
    static int checks, dispatches, stateWrites, nativeHits, originalDeaths, life, id = 39;
    static double damage;
    static bool queued = true, localHit = true, elite, done, finishHit;
    static int hostDeaths, clientDeaths, notices, eyeOutros;
    static Dictionary<int,Mob>? encounter;
    static readonly HashSet<Mob> retiredParts = new(ReferenceEqualityComparer.Instance);
    static readonly List<Mob> deathEntries = new();
    static ShootGridPattern? grid;
    static Mob? boundBoss;
    static string packet = "";
    static NetNode.MobEventUpdate sent;

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static MethodInfo Method(Type type, string name) => type.GetMethod(name, Any) ?? throw new MissingMethodException(type.FullName, name);
    static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
        checks++;
    }
    static void Stub(Type type, string name, string prefix) =>
        Hooks.Patch(Method(type, name), prefix: new HarmonyMethod(typeof(BossCombatReplayChecks), prefix));
    static bool Identity(Mob __0, ref int __1, ref bool __result)
    {
        __1 = encounter == null ? id : encounter.Single(pair => ReferenceEquals(pair.Value,__0)).Key;
        __result = __1 > 0;
        return false;
    }
    static bool YesIfLocal(ref bool __result) { __result = localHit; return false; }
    static bool HasQueue(ref bool __result) { __result = queued; return false; }
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool IsBoss(Mob __0, ref bool __result) { __result = __0 is dc.en.mob.Boss && __0 is not HandBase; return false; }
    static bool Generation(ref int __0, ref bool __result) { __0 = 1880977072; __result = true; return false; }
    static bool BindHit(ref Mob __result) { __result = boundBoss!; return false; }
    static bool BindDeath(NetNode.MobDie __0, ref Mob __result)
    {
        __result = encounter == null ? boundBoss! : encounter[__0.MobIndex];
        return false;
    }
    static bool MobType(Mob __0, ref string __result) { __result = __0.GetType().Name; return false; }
    static bool Capture(ref NetNode.MobEventUpdate __0, ref bool __result)
    {
        sent = __0;
        packet = sent.Events.Single(); // SendCombatRow consumes a reusable one-element buffer.
        return !(__result = true);
    }
    // The terms of a strike have their own rows in Test-HitVerdict.
    static bool Terms(ref StrikeTerms __result) { __result = new(23284, 0, 0, 0, 0); return false; }
    static bool Suppressed(Mob mob) => new[]{"clientPendingSuppressedMobDies","clientPendingSuppressedBossDies"}
        .Any(name => ((HashSet<Mob>)typeof(Sync).GetField(name, Any)!.GetValue(null)!).Contains(mob));
    static bool Skip() => false;
    static bool Pointer(object __instance, ref nint __result) { __result = RuntimeHelpers.GetHashCode(__instance); return false; }
    static bool Dispatched() { dispatches++; return false; }
    static bool StateWrite() { stateWrites++; return false; }
    static bool NativeHit(Mob __0, double __1)
    {
        nativeHits++;
        damage = __1;
        if (finishHit && __0 is Eye)
        {
            // Pinned Eye.tryToPreventDeath leaves 1 HP and enters GiantDeath. The
            // native Eye.canReceiveAttack rejects further attacks during that scene.
            if (eyeOutros == 0) { eyeOutros++; life = 1; }
        }
        else if (finishHit) HostKill(__0);
        return false;
    }
    static void HostKill(Mob target)
    {
        // Pinned Entity.kill calls virtual onDie with positive HP, then writes zero.
        Hook_Mob.orig_onDie body = _ => { hostDeaths++; done = true; };
        Method(typeof(Sync), "Hook_Mob_onDie").Invoke(null, new object[]{body, target});
        life = 0;
    }
    static Action<int>? observeNotice;
    static bool Notice(int __0) { notices++; observeNotice?.Invoke(__0); return false; }
    static bool ReplicaDie(Mob __instance)
    {
        deathEntries.Add(__instance);
        Hook_Mob.orig_onDie body = mob => { clientDeaths++; done = true; retiredParts.Add(mob); };
        Method(typeof(Sync), "Hook_Mob_onDie").Invoke(null, new object[]{body, __instance});
        // Pinned Giant.onDie retires both hands and the Eye through their own virtuals.
        if (encounter != null && __instance is Giant)
            foreach (var part in encounter.Values.Where(mob => !ReferenceEquals(mob,__instance)))
                if (!retiredParts.Contains(part)) part.onDie();
        return false;
    }
    static void BeforeDeath(Mob self, AttackData attack, double before) { originalDeaths++; }

    public static ShootGridPattern? ReadGrid() => grid;
    public static void SetGrid(ShootGridPattern value) => grid = value;
    public static dc.libs.RandDeck? EmptyDeck() => null;
    public static Giant? PartOwner() => encounter?.Values.OfType<Giant>().Single();
    public static bool LegacyGrid(ref ShootGridPattern __result) { __result = Blank<ShootGridPattern>(); return false; }
    public static void SetLife(int value) => life = value;
    public static int GetLife() => life;
    public static int MaxLife() => 66525;
    public static int Direction() => -1;
    public static bool Destroyed() => false;
    public static bool Done(dc.Entity self) => encounter == null ? done : self is Mob mob && retiredParts.Contains(mob);
    public static bool Elite() => elite;
    public static int FinalDamage() => 23284;
    static IEnumerable<CodeInstruction> ProxyField(MethodBase __originalMethod)
    {
        string replacement = __originalMethod.Name switch
        {
            "set_life" => nameof(SetLife), "get_life" => nameof(GetLife), "get_maxLife" => nameof(MaxLife),
            "get_destroyed" => nameof(Destroyed), "get_dir" => nameof(Direction), "get_finalDmg" => nameof(FinalDamage),
            "get_onDieDone" => nameof(Done), "get_elite" => nameof(Elite),
            "set_shootGrid" => nameof(SetGrid), "get_shootGridPatterns" => nameof(EmptyDeck),
            "get_giant" => nameof(PartOwner), "get_shootGrid" => nameof(ReadGrid), _ => throw new MissingMethodException(__originalMethod.Name)
        };
        if (__originalMethod.Name is "set_life" or "set_shootGrid") yield return new CodeInstruction(OpCodes.Ldarg_1);
        if (__originalMethod.Name == "get_onDieDone") yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Call, Method(typeof(BossCombatReplayChecks), replacement));
        yield return new CodeInstruction(OpCodes.Ret);
    }

    public static void Run(string path, int eyeLife, double eyeHint)
    {
        using var module = ModuleDefinition.ReadModule(path);
        var product = module.GetType(typeof(Sync).FullName);
        bool Calls(MethodDefinition m, string target) => m.HasBody && m.Body.Instructions.Any(op =>
            op.Operand is MethodReference member && member.Name == target);
        Check(product.Methods.Any(m => Calls(m, "Hook_Mob_beforeTryToPreventDeath") && Calls(m, "add_beforeTryToPreventDeath")),
            "shared pre-death callback registered before native virtual death dispatch");
        Check(product.Methods.Any(m => m.Name == "ApplyIncomingMobHits" && Calls(m, "ApplyIncomingDamageIntent")),
            "host network receive uses the tested damage branch");

        var sync = typeof(Sync);
        var properties = new[]{"set_life","get_life","get_maxLife","get_destroyed","get_dir","get_onDieDone"}.Select(n => Method(typeof(dc.Entity), n))
            .Append(Method(typeof(Mob), "get_elite"));
        foreach (var method in properties.Append(Method(typeof(HandBase), "get_shootGrid")).Append(Method(typeof(AttackData), "get_finalDmg")))
            Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(BossCombatReplayChecks), nameof(ProxyField)));
        foreach (var method in new[]{Method(typeof(HandBase),"set_shootGrid"),Method(typeof(HandBase),"get_shootGridPatterns"),
            Method(typeof(HandBase),"get_giant"),Method(typeof(Eye),"get_giant")})
            Hooks.Patch(method, transpiler: new HarmonyMethod(typeof(BossCombatReplayChecks), nameof(ProxyField)));
        Stub(typeof(HaxeProxy.Runtime.HaxeProxyBase), "get_HashlinkPointer", nameof(Pointer));
        Stub(sync, "SelectLocalGrid", nameof(LegacyGrid));
        Stub(sync, "ResolvePeerHitSource", nameof(Skip));
        Stub(sync, "TryGetMobSyncId", nameof(Identity));
        Stub(sync, "IsDamageFromLocalPlayer", nameof(YesIfLocal));
        Stub(sync, "HasLocalQueuedOrChargingSkill", nameof(HasQueue));
        Stub(sync, "IsMobCulledLocally", nameof(Skip));
        Stub(sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers", true)!, "IsBossMob", nameof(IsBoss));
        Stub(sync.Assembly.GetType(sync.Namespace + ".MobSyncTrace", true)!, "get_Enabled", nameof(Skip));
        foreach (var route in new[]{"ProcessClientOldSkillQueue","ProcessClientOldSkillPrepare","ProcessClientOldSkillExecute","ProcessClientNewSkillExecute","ProcessClientContactAttack"})
            Stub(sync, route, nameof(Dispatched));
        Stub(sync, "ApplyAuthoritativeLifeState", nameof(StateWrite));
        Stub(sync, "TryWakeMobForForcedSimulation", nameof(Skip));
        Stub(sync, "TryReplayIncomingSpecialHitReaction", nameof(NativeHit));

        var hand = Blank<Hand>();
        var boss = Blank<Behemoth>();
        var giant = Blank<Giant>();
        var enqueue = Method(sync, "TryQueueClientMobAttack");
        void Route(Mob target, string skill, bool expected)
        {
            dispatches = 0;
            enqueue.Invoke(null, new object?[]{target, skill, false, null, 1, 1});
            Check(dispatches == (expected ? 1 : 0), target.GetType().Name + " " + skill + " grid=" + (grid != null));
        }
        var gridSkills = new[]{"shootGrid", "@oldprep:shootGrid", "@oldcc:shootGrid", "@oldexec:shootGrid", "@oldexec: shootGrid "};
        foreach (var skill in gridSkills) { grid = null; Route(hand, skill, true); }
        grid = null;
        Route(Blank<SecondaryHand>(), "@oldprep:shootGrid", true);
        Route(hand, "@oldexec:bulletHell", true);
        Route(hand, "@oldprep:shootGridExtra", true);
        Route(hand, "@newexec:shootGrid", true);
        Route(boss, "shootGrid", true);
        grid = Blank<ShootGridPattern>();
        foreach (var skill in gridSkills) Route(hand, skill, true);

        var pending = sync.GetNestedType("PendingMobHitApply", Any)!;
        var replay = Method(sync, "ApplyIncomingDamageIntent");
        void Receive(Mob target, bool isBoss, double hint, bool expectNative)
        {
            stateWrites = nativeHits = 0;
            damage = -1;
            var hit = Activator.CreateInstance(pending, target, 2, 3829, 3829, 66525, false, 39, isBoss, true, hint);
            replay.Invoke(null, new[]{target, hit});
            Check(expectNative ? nativeHits == 1 && damage == hint && stateWrites == 0 : nativeHits == 0 && stateWrites == 0,
                $"damage {target.GetType().Name} isBoss={isBoss} queued={queued} hint={hint}");
        }
        Receive(boss, true, 23284, true);
        Receive(boss, true, 0, false);
        Receive(giant, true, 23284, true);
        Receive(hand, false, 931, true);
        queued = false;
        Receive(giant, true, 931, true);

        var death = Method(sync, "Hook_Mob_beforeTryToPreventDeath");

        var clear = Method(sync, "ClearSuppressedClientBossDie");
        var scope = Method(sync, "RunWithAuthoritativeClientMobDie").CreateDelegate<Action<Mob,Action>>();
        var handler = Blank<Sync>();
        var attack = Blank<AttackData>();
        Hook_Mob.orig_beforeTryToPreventDeath original = BeforeDeath;
        void Lethal(string name, bool defer, bool retain = false, Mob? target = null)
        {
            target ??= boss;
            originalDeaths = 0;
            life = -3156;
            death.Invoke(handler, new object[]{original,target,attack,3829.0});
            Check(originalDeaths == 1 && life == (defer ? 3829 : -3156) &&
                Suppressed(target) == (defer && localHit), name);
            if (!retain) clear.Invoke(null, new object[]{target});
        }
        Stub(sync, "IsSyncMob", nameof(Yes));
        Lethal("solo native lethal transition", false);
        var node = Blank<NetNode>();
        var role = typeof(NetNode).GetField("_role", Any)!;
        using var alive = new CancellationTokenSource();
        typeof(NetNode).GetField("_useSteamTransport", Any)!.SetValue(node, true);
        typeof(NetNode).GetField("_cts", Any)!.SetValue(node, alive);
        sync.Assembly.GetType("DeadCellsMultiplayerMod.LobbySession", true)!.GetProperty("NetRef", Any)!.SetValue(null, node);
        role.SetValue(node, Enum.Parse(role.FieldType, "Host"));
        Lethal("host native lethal transition", false);
        role.SetValue(node, Enum.Parse(role.FieldType, "Client"));
        Lethal("client local lethal stays hittable and reports its intent", true);
        localHit = false;
        Lethal("client environmental lethal starts no speculative outro or local hit report", true);
        localHit = true;
        scope(boss, () => Lethal("authoritative client death runs native", false));
        id = 0;
        Lethal("a live unbound replica waits for binding before delivery", true);
        var eye = Blank<Eye>();
        var beholder = Blank<Beholder>();
        var king = Blank<KingsHand>();
        var archer = Blank<dc.en.mob.Archer>();
        Lethal("Giant Eye cannot start a speculative GiantDeath", true, target: eye);
        Lethal("Giant hand can still break and expose the Eye", false, target: hand);
        Lethal("Beholder cannot enter a private dying phase", true, target: beholder);
        Lethal("Throne keeps native KingsHand outro on the host", true, target: king);
        elite = true;
        originalDeaths = 0;
        life = -3156;
        death.Invoke(handler, new object[]{original,archer,attack,3829.0});
        Check(originalDeaths == 1 && life == 1 && !Suppressed(archer),
            "unbound rune guardian waits at one HP for its published identity, life=" + life);
        elite = false;
        Lethal("ordinary Archer keeps native hit feedback", false, target: archer);

        id = 39;
        queued = true;
        boundBoss = boss;
        foreach (string name in new[]{"IsKnownRemoteHitSenderOnHost","ShouldAcceptPacketGenerationLocked"})
            Stub(sync, name, nameof(Yes));
        foreach (string name in new[]{"PruneInvalidTrackedMobsLocked","TryApplyHostMobHitCombatRefresh","QueueHostMobDirty","GetSyncX","GetSyncY"})
            Stub(sync, name, nameof(Skip));
        foreach (var method in sync.GetMethods(Any).Where(m => m.Name is "GetWorldX" or "GetWorldY"))
            Hooks.Patch(method, prefix: new HarmonyMethod(typeof(BossCombatReplayChecks), nameof(Skip)));
        Stub(sync, "TryGetCurrentLevelIdentityToken", nameof(Generation));
        Stub(sync, "ResolveMobFromHitLocked", nameof(BindHit));
        Stub(sync, "BuildMobStateTypeSignature", nameof(MobType));
        Stub(typeof(NetNode), "SendCombatRow", nameof(Capture));
        Stub(typeof(GuestStrikes), "Terms", nameof(Terms));
        Lethal("Bridge 13 pre-death callback defers to host", true, retain: true);
        Hook_Mob.orig_onDamage feedback = (mob, hit) => {};
        Method(sync, "Hook_Mob_onDamage").Invoke(handler, new object[]{feedback, boss, attack});
        node.FlushMobHits();
        Check(sent.Index == 39 && sent.Generation == 1880977072 && packet == "hit2|1|23284|0|0|0|-|0|0|0|0|0|0" && life == 3829 &&
            !Suppressed(boss), "real onDamage sends one strike and restores the replica");
        string line = $"{sent.Index},{sent.X},{sent.Y},{sent.Dir},{sent.Generation},{sent.Type}\u00A7{packet}";
        Check(NetNode.TryParseCombatEvents(line, true, 2, out var strikes, out _), "wire parser accepts the reported strike");
        var decoded = strikes!.Single();
        role.SetValue(node, Enum.Parse(role.FieldType, "Host"));
        stateWrites = nativeHits = 0;
        var receive = sync.GetMethod("ApplyIncomingMobHits", Any, null,
            new[]{typeof(IReadOnlyList<NetNode.MobHit>), typeof(int), typeof(int), typeof(bool)}, null)!;
        receive.Invoke(null, new object[]{new[]{decoded}, 0, 1, false});
        // The native damage endpoint in this fixture rejects this hit. The guest gets a refusal for
        // his strike and the boss keeps its HP; a later native hit can still succeed.
        Check(nativeHits == 1 && damage == 23284 && stateWrites == 0 && sent.Index == 39 && packet.StartsWith("hitres|2|1|none|0|0|-|"),
            "queued host processes the strike once and refuses it, " + packet);
        Stub(sync, "TryGetHostBossPhaseSuccessor", nameof(Skip));
        Stub(sync, "RememberHostDeathTombstoneLocked", nameof(Skip));
        Stub(sync, "RemoveTrackedMobLocked", nameof(Skip));
        Stub(typeof(NetNode), "SendMobDie", nameof(Notice));
        Stub(sync, "ResolveMobFromDieLocked", nameof(BindDeath));
        Stub(sync, "TryDeferCulledClientMobDeath", nameof(Skip));
        foreach (var endpoint in new[]{typeof(Mob),typeof(Behemoth),typeof(Beholder),typeof(Giant),typeof(KingsHand),typeof(dc.en.mob.Archer),typeof(Hand),typeof(Eye)}
            .Select(t => Method(Method(t, "onDie").DeclaringType!, "onDie")).Distinct())
            Hooks.Patch(endpoint, prefix: new HarmonyMethod(typeof(BossCombatReplayChecks), nameof(ReplicaDie)));
        var receiveDeath = Method(sync, "ApplyIncomingMobDies");
        boundBoss = eye;
        life = eyeLife;
        finishHit = true;
        // Feed the recorded Eye amount into the real parser and batched host receiver.
        object?[] fields = {FormattableString.Invariant($"hit|0|{eyeHint:R}"),42,0d,0d,2,"Eye",sent.Generation,null};
        Check((bool)Method(typeof(NetNode), "TryParseMobHitEvent").Invoke(null, fields)!, "Giant Eye packet parses");
        var eyeHit = (NetNode.MobHit)fields[7]!;
        receive.Invoke(null, new object[]{new[]{eyeHit,eyeHit},0,2,false});
        Check(damage == eyeHint && life == 1 && eyeOutros == 1 && hostDeaths == 0 && notices == 0,
            "Eye terminal hit preserves the one native outro and waits for its owner callback");
        boundBoss = giant;
        life = 205572;
        HostKill(giant);
        Check(hostDeaths == 1 && notices == 1, "Giant cinematic owner kill publishes exactly once");
        life = 117;
        done = false;
        Hook_Mob.orig_onDie phaseContinues = _ => life = 700;
        Method(sync, "Hook_Mob_onDie").Invoke(null,new object[]{phaseContinues,giant});
        Check(notices == 1 && life == 700, "a rebuilt living phase keeps its mapping and sends no death");
        foreach (Mob target in new Mob[]{boss, beholder, giant, king, archer})
        foreach (bool remote in new[]{false,true})
        {
            boundBoss = target;
            elite = target == archer;
            ++id;
            life = target == giant ? 205572 : 1918;
            done = false;
            finishHit = true;
            nativeHits = hostDeaths = clientDeaths = notices = 0;
            role.SetValue(node, Enum.Parse(role.FieldType, "Host"));
            if (remote)
                receive.Invoke(null, new object[]{new[]{decoded,decoded}, 0, 2, false});
            else
                HostKill(target);
            Check(hostDeaths == 1 && notices == 1 && nativeHits == (remote ? 1 : 0),
                $"{target.GetType().Name} {(remote ? "client" : "host")} lethal publishes one native death at positive callback HP");
            role.SetValue(node, Enum.Parse(role.FieldType, "Client"));
            done = false;
            life = 1;
            var die = new NetNode.MobDie(1,id,0,0,1880977072,target.GetType().Name);
            receiveDeath.Invoke(null, new object[]{new[]{die,die}});
            receiveDeath.Invoke(null, new object[]{new[]{die}});
            Check(done && life == 0 && clientDeaths == 1 && notices == 1,
                $"{target.GetType().Name} replica completes once after resends (done={done}, HP={life}, deaths={clientDeaths}, sends={notices})");
            // The following iteration uses a fresh network identity in another arena.
            ((HashSet<Mob>)sync.GetField("clientCompletedAuthoritativeBossDeaths", Any)!.GetValue(null)!).Clear();
        }
        elite = false;
        encounter = new(){{139,Blank<Giant>()},{140,Blank<Hand>()},{141,Blank<Hand>()},{142,Blank<Eye>()}};
        retiredParts.Clear();
        deathEntries.Clear();
        var noticesForParts = encounter.Select(pair =>
            new NetNode.MobDie(1,pair.Key,0,0,1880977072,pair.Value.GetType().Name)).ToArray();
        receiveDeath.Invoke(null, new object[]{noticesForParts});
        receiveDeath.Invoke(null, new object[]{noticesForParts});
        foreach (var pair in encounter)
            Check(retiredParts.Contains(pair.Value) && deathEntries.Count(mob => ReferenceEquals(mob,pair.Value)) == 1,
                $"Giant owner and part notice batch plus resend enters native {pair.Value.GetType().Name} {pair.Key} once (retired={retiredParts.Contains(pair.Value)}, entries={deathEntries.Count(mob => ReferenceEquals(mob,pair.Value))})");
        role.SetValue(node, Enum.Parse(role.FieldType, "Host"));
        var outer = Method(sync, "RunStoryDeath").CreateDelegate<Action<Mob,Action>>();
        var baseDie = Method(sync, "Hook_Mob_onDie").CreateDelegate<Action<Hook_Mob.orig_onDie,Mob>>();
        var order = new List<string>();
        observeNotice = wireId => order.Add("wire-" + wireId);
        retiredParts.Clear();
        var owner = encounter[139];
        void BaseDeath(Mob actor) => baseDie(m => retiredParts.Add(m), actor);
        outer(owner, () => {
            BaseDeath(owner);
            foreach (var part in encounter.Where(p => p.Key != 139)) { BaseDeath(part.Value); order.Add("retire-" + part.Key); }
            order.Add("door"); order.Add("giantKilled"); order.Add("achievements");
            Check(order.All(step => !step.StartsWith("wire-")), "Giant base, both hands, Eye, door and achievements precede transport");
        });
        Check(order.SequenceEqual(new[]{"retire-140","retire-141","retire-142","door","giantKilled","achievements",
            "wire-139","wire-140","wire-141","wire-142"}), "outer native return publishes owner first then both hands and Eye");
        order.Clear();
        try { outer(owner, () => { BaseDeath(owner); throw new InvalidOperationException("fixture native abort"); }); }
        catch (InvalidOperationException ex) when (ex.Message == "fixture native abort") { }
        Check(order.Count == 0, "aborted outer callback publishes no terminal notice");
        observeNotice = null;
        encounter = null;
        Console.WriteLine($"BOSS COMBAT REPLAY PASS {checks}/{checks}");
    }
}
