using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.en.mob.boss.giant;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HarmonyLib;
using HaxeProxy.Runtime;
using HashlinkNET.Bytecode;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

// The end of an entrance scene on the guest. The game's own code locks and frees the brains: Mob.lockAiS, unlockAi and aiLocked, the last
// steps of every scene, Giant.setReady and the hand's idle clock run from the pinned bytecode. The product decides through its real
// Mob.preUpdate hook, and OptClient's real decision says when that hook is skipped.
public static partial class BossReplicaOwnerChecks
{
    private const int BrainLock = 54525952; // Entity.cd key of #1097, #1100 and #1101
    private const int Second = 60;
    private sealed record Scene(Boss Boss);
    private static readonly object noRush = new();
    private static readonly Dictionary<Mob, Cooldown> brains = new();
    private static readonly Dictionary<HandBase, double> idleTime = new();
    private static readonly Dictionary<Mob, int> thoughts = new(), choices = new(), lockCalls = new();
    private static readonly GHAction attack = Blank<GHAction.GH_Stomp>();
    private static readonly MobSync receiver = Blank<MobSync>();
    private static readonly MethodInfo beforeUpdate = Method(Sync, "Hook_Mob_preUpdate");
    private static Hook_Boss.hook_setReady? bossReady;
    private static OptClientState<Mob> tracking = null!;
    private static readonly OptClientRules.Sampler sampler = new(false);

    private static bool Brain(object key) => key is int k && k == BrainLock;
    // The Collector's and the Queen's aiLocked (#7651, #8739) ask this one first.
    private static bool Locked(Mob mob) => (bool)Vm(1097, mob)!;

    public static bool CaptureReady(Hook_Boss.hook_setReady __0) { bossReady = __0; return false; }
    public static bool NativeLock(Mob __instance, double __0)
    {
        lockCalls[__instance] = lockCalls.GetValueOrDefault(__instance) + 1;
        // The Gardener's refuses while one of her attacks charges. Both write the same key.
        Vm(__instance switch { Death => 10706, GardenerBoss => 9427, _ => 1100 }, __instance, __0);
        return false;
    }
    public static bool NativeUnlock(Mob __instance) { Vm(1101, __instance); return false; }
    public static bool NativeLockTime(Mob __instance, ref double __result) { __result = (double)Vm(1098, __instance)!; return false; }
    public static bool NativeReady(Boss __instance) { SetReady(__instance); return false; }
    public static bool NativeIsReady(Boss __instance, ref bool __result) { __result = (bool)Vm(4443, __instance)!; return false; }

    // Boss.setReady is virtual. Every override begins with the base method (#4442), where the mod's hook sits.
    private static void SetReady(Boss boss, int body = 0)
    {
        int own = boss switch
        {
            TimeKeeper => 7438, Beholder => 7515, Collector => 7647, Giant => 7807, Queen => 8700, Death => 10712, Dooku => 10933,
            Behemoth => 11645, Medusa => 12279, MamaTick => 20498, _ => 4442
        };
        Require(body == 0 || body == own, $"#{body} for a {boss.GetType().Name}");
        if (own != 4442)
        {
            var first = boot.GetFunctionById(own).Opcodes[0];
            Require(first.Kind == HlOpcodeKind.Call1 && first.Parameters.ToArray()[1] == 4442, "no base call first in #" + own);
        }
        if (own == 7807) Vm(7807, boss); else BaseReady(boss);
    }
    private static void BaseReady(Boss boss)
    {
        Hook_Boss.orig_setReady raw = self => Vm(4442, self);
        if (bossReady == null) raw(boss); else bossReady(raw, boss);
    }

    private static void Think(Mob mob)
    {
        thoughts[mob] = thoughts.GetValueOrDefault(mob) + 1;
        if (mob is HandBase) Run(7769, 0, 5, mob);
    }
    private static void Choose(HandBase hand)
    {
        choices[hand] = choices.GetValueOrDefault(hand) + 1;
        hand.curAction = attack; // #7739, called with what #7859 has picked
        idleTime[hand] = 0;
    }

    private struct View : OptClientRules.IView<Mob, Level>
    {
        public void Role(out bool host, out bool client) { host = (bool)Call("IsHost", net)!; client = (bool)Call("IsClient", net)!; }
        public bool MobsSyncEnabled() => true;
        public bool Destroyed(Mob mob) => mob.destroyed;
        public Level Level(Mob mob) => mob._level;
        public bool SyncByType(Mob mob) => (bool)Call("IsSyncMobByType", mob)!;
        public bool BossIntroCineActive() => intro;
        public bool IsBoss(Mob mob) => BossSyncHelpers.IsBossMob(mob);
        public bool QueuedOrChargingSkill(Mob mob) => (bool)Call("HasLocalQueuedOrChargingSkill", mob)!;
        public bool IdentityReady() => (bool)Field(Sync, "s_levelIdentityReady").GetValue(null)!;
        public int IdentityToken() => (int)Field(Sync, "s_levelIdentityToken").GetValue(null)!;
        public Level CurrentLevel() => (Level)Field(Sync, "currentLevel").GetValue(null)!;
        public bool Pending() => false;
    }
    private static bool OptClientSkips(Mob mob)
    {
        var view = new View();
        var hit = default(OptClientRules.HitInfo);
        return OptClientRules.Decide<Mob, Level, View>(mob, ref view, tracking, sampler, ref hit) == OptClientRules.Reason.Hit;
    }

    // Level.update (#2386) runs every preUpdate before the first fixed step. A fixed step takes two frames.
    private static void Frames(int count, params Mob[] mobs)
    {
        for (; count > 0; count--)
        {
            frame++;
            foreach (var mob in mobs)
                if (!OptClientSkips(mob)) beforeUpdate.Invoke(receiver, new object[] { (Hook_Mob.orig_preUpdate)(_ => { }), mob });
            if ((int)frame % 2 == 0)
                foreach (var mob in mobs) Run(1130, 238, 240, mob);
            foreach (var hand in mobs.OfType<HandBase>()) Run(7768, 92, 99, hand);
            foreach (var (mob, held) in brains.ToArray())
                if (--held.Frames <= 0) brains.Remove(mob);
        }
    }

    // A step of a scene. Its closure holds the scene, a list of captured values or the boss itself.
    private static void Step(Boss boss, (int Body, int From, int To) step)
    {
        var code = boot.GetFunctionById(step.Body).Opcodes.Skip(step.From).Take(step.To - step.From + 1).ToArray();
        object closure = code.Any(op => op.Kind == HlOpcodeKind.EnumField) ? new object?[] { null, null, new Scene(boss) } :
            code.Any(op => op.Kind is HlOpcodeKind.Field or HlOpcodeKind.GetThis) ? new Scene(boss) : boss;
        Run(step.Body, step.From, step.To, closure);
    }
    private static (int, int, int) Whole(int body) => (body, 0, 4);

    private static void InstallBrains()
    {
        Fields(typeof(Mob), "queuedSkill", "queuedOldSkill", "aTarget", "nemesisTarget");
        Fields(typeof(dc.Entity), "_team", "dx", "dy", "bdx", "bdy");
        Fields(typeof(Level), "teamMob");
        foreach (var name in new[] { "getChargingOldSkill", "getChargingNewSkill" }) Patch(typeof(Mob), name, nameof(Skip));
        foreach (var type in new[] { typeof(Mob), typeof(Death), typeof(GardenerBoss) }) Patch(type, "lockAiS", nameof(NativeLock));
        Patch(typeof(Mob), "unlockAi", nameof(NativeUnlock));
        Patch(typeof(Mob), "getAiLockS", nameof(NativeLockTime));
        Patch(typeof(Boss), "isReady", nameof(NativeIsReady));
        Patch(typeof(Boss), "setReady", nameof(NativeReady));
        Patch(typeof(Giant), "setReady", nameof(NativeReady));
        Patch(typeof(Hook_Boss), "add_setReady", nameof(CaptureReady));
        // BossEntrance installs these alongside the base hook. BossState exercises both Collector callbacks.
        Patch(typeof(Hook_Collector), "add_setReady", nameof(Skip));
        Patch(typeof(Hook_Collector), "add_onCooldownEnd", nameof(Skip));
        // The other suites do without the brain. Here the product's own lock has to run.
        Hooks.Unpatch(Method(Sync, "TryLockClientMobAiAuthority"), Method(typeof(BossReplicaOwnerChecks), nameof(Skip)));
        var product = Sync.GetNestedType("BossEntrance", Any);
        if (product != null)
        {
            Method(product, "Install").Invoke(null, null);
            Require(bossReady != null, "Boss.setReady hook installed");
        }
        object Of(string name) => Field(Sync, name).GetValue(null)!;
        tracking = new OptClientState<Mob>(Of("Sync"), (List<Mob>)Of("trackedMobs"), (Dictionary<Mob, int>)Of("trackedMobIndices"),
            (HashSet<Mob>)Of("clientAiLockedMobs"), (HashSet<Mob>)Of("clientActiveNetworkAttackMobs"),
            (Dictionary<Mob, double>)Of("clientNetworkAttackStartFrame"), (HashSet<Mob>)Of("clientBossSkillCallbackLeaseMobs"),
            (Dictionary<Mob, int>)Of("MobToId"));
    }

    private static void Forget()
    {
        brains.Clear(); idleTime.Clear(); thoughts.Clear(); choices.Clear(); lockCalls.Clear();
        intro = false;
    }

    // The guest's Giant as his constructor leaves him: #7903:44-51 locks both hands. Then the replica waits in the arena.
    private static (Giant Giant, Mob[] All) Arena(bool ready = false)
    {
        Forget();
        var (_, giant) = Seats();
        giant.ready = ready;
        Run(7903, 44, 51, giant);
        Mob[] all = { giant, giant.leftHand, giant.rightHand, giant.eye };
        Frames(10, all);
        Require(all.All(m => tracking.Locked.Contains(m) && Locked(m)), "the waiting Giant is locked");
        Require(OptClientSkips(giant.leftHand) && OptClientSkips(giant.rightHand), "OptClient skips the hook of the waiting hands");
        return (giant, all);
    }

    // Six seconds without a word from the host. His own Giant began 5.1 to 5.4 s after the guest's scene in the three recorded fights.
    private static void Quiet(Mob[] all, params Mob[] hands)
    {
        thoughts.Clear(); choices.Clear(); lockCalls.Clear();
        for (int i = 1; i <= 6 * Second; i++)
        {
            Frames(1, all);
            foreach (var hand in hands)
                if (choices.ContainsKey(hand))
                    throw new Exception(FormattableString.Invariant($"own attack of a {((HandBase)hand).giant.GetType().Name} hand {i / (double)Second:0.00} s after the scene"));
        }
        var free = all.Where(m => !Locked(m)).Select(m => m.GetType().Name).ToArray();
        Require(free.Length == 0, "free: " + string.Join(", ", free));
        Require(thoughts.Count == 0, "thinks on its own: " + string.Join(", ", thoughts.Select(t => t.Key.GetType().Name + " " + t.Value)));
        Require(all.All(m => lockCalls.GetValueOrDefault(m) <= 1), "more than one native lock for an enemy and a scene");
    }

    private static readonly (string Name, (int, int, int) Unlock, (int, int, int) Ready)[] GiantScenes =
    {
        ("the speech", Whole(11881), Whole(11882)), ("the short scene", Whole(11951), Whole(11952)),
        ("the skipped speech", (11956, 199, 203), (11956, 204, 208)),
        ("the Boss Rush scene", Whole(12128), Whole(12129)), ("the skipped Boss Rush scene", (12132, 169, 173), (12132, 174, 178))
    };

    // Unlock and setReady run in one frame. The Gardener's constructor gets her ready first, and her scene goes on for seconds.
    private static readonly (Type Boss, string Scene, bool Counted, (int, int, int)[] End)[] OtherScenes =
    {
        (typeof(Behemoth), "EnterRoomBoss", true, new[] { Whole(12170), Whole(12174) }),
        (typeof(Behemoth), "EnterDualBehemoth", true, new[] { Whole(11725), Whole(11726) }),
        (typeof(Beholder), "EnterRoomBoss", true, new[] { Whole(12170), Whole(12174) }),
        (typeof(TimeKeeper), "EnterRoomBoss", true, new[] { Whole(12170), Whole(12174) }),
        (typeof(Death), "EnterRoomDeathBoss", true, new[] { (12230, 0, 2), (12234, 0, 2) }),
        (typeof(GardenerBoss), "EnterRoomGardenerBoss", true, new[] { (12236, 88, 90), (12236, 91, 93) }),
        (typeof(Queen), "EnterRoomQueenBoss", true, new[] { Whole(18149), Whole(18150) }),
        (typeof(Queen), "EnterRoomQueenBoss again", true, new[] { Whole(18182), Whole(18183) }),
        (typeof(Queen), "EnterRoomQueenBoss skipped", true, new[] { (18098, 85, 89), (18098, 90, 94) }),
        (typeof(KingsHand), "EnterThroneRoom", true, new[] { Whole(12509), Whole(12513) }),
        (typeof(KingsHand), "EnterThroneBossRush", true, new[] { Whole(12404), Whole(12408) }),
        (typeof(KingsHand), "EnterThroneRoomAsKing", true, new[] { Whole(12635), Whole(12636) }),
        (typeof(Collector), "StartCollectorFight", true, new[] { Whole(15983), Whole(15988) }),
        (typeof(Collector), "StartCollectorFight again", true, new[] { Whole(16024), Whole(16029) }),
        (typeof(Collector), "StartCollectorFightAlt", true, new[] { Whole(16120), Whole(16125) }),
        (typeof(Collector), "StartCollectorFightAlt again", true, new[] { Whole(16162), Whole(16167) }),
        (typeof(Dooku), "EnterDookuBossRoom", true, new[] { (10836, 256, 258), (10836, 374, 376) }),
        (typeof(DookuBeast), "FakeKillDooku", true, new[] { Whole(13180), Whole(13181) }),
        (typeof(Medusa), "EnterRoomMedusa", false, new[] { (12327, 0, 2), (12328, 0, 2) }) // ModEntry does not count this scene as an intro.
    };

    private static void BrainCases()
    {
        InstallBrains();
        foreach (var (name, unlock, ready) in GiantScenes) Row("guest first, after " + name, () =>
        {
            var (giant, all) = Arena();
            intro = true; Frames(3 * Second, all);
            Step(giant, unlock); Step(giant, ready); intro = false;
            Require(giant.ready && !Locked(giant) && !Locked(giant.leftHand) && !Locked(giant.rightHand) && Locked(giant.eye), "the scene frees the body and both hands");
            Quiet(all, giant.leftHand, giant.rightHand);
        });
        Row("no scene, ReadyBossWithoutIntro", () =>
        {
            var (giant, all) = Arena();
            Field(typeof(DeadCellsMultiplayerMod.ModEntry), "me").SetValue(null, Hero);
            level.boss = giant;
            Method(typeof(DeadCellsMultiplayerMod.ModEntry), "ReadyBossWithoutIntro").Invoke(null, null);
            Require(giant.ready, "the Giant got ready");
            Quiet(all, giant.leftHand, giant.rightHand);
        });
        Row("host first, his attack runs over the end of the guest's scene", () =>
        {
            var (giant, all) = Arena();
            var skillType = typeof(Mob).GetProperty("queuedSkill")!;
            object charge = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(skillType.PropertyType);
            intro = true; Frames(Second, all);
            Call("MarkClientNetworkAttackActive", giant.leftHand); skillType.SetValue(giant.leftHand, charge);
            Frames(5, all);
            Require(!Locked(giant.leftHand) && Locked(giant.rightHand), "only the attacking hand is free in the scene");
            Step(giant, Whole(11881)); Step(giant, Whole(11882)); intro = false;
            Frames(20, all);
            Require(!Locked(giant.leftHand), "the cure stopped an attack of the host");
            Require(Locked(giant.rightHand), "the other hand is free");
            skillType.SetValue(giant.leftHand, null);
            idleTime.Clear();
            Quiet(all, giant.leftHand, giant.rightHand);
        });
        Row("the host's attacks after the scene still get a free hand", () =>
        {
            var (giant, all) = Arena();
            var skillType = typeof(Mob).GetProperty("queuedSkill")!;
            object charge = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(skillType.PropertyType);
            intro = true; Frames(Second, all);
            Step(giant, Whole(11881)); Step(giant, Whole(11882)); intro = false;
            Frames(5, all);
            foreach (var hand in new[] { giant.leftHand, giant.rightHand, giant.leftHand })
            {
                var other = hand == giant.leftHand ? giant.rightHand : giant.leftHand;
                Call("MarkClientNetworkAttackActive", hand); skillType.SetValue(hand, charge);
                Frames(40, all);
                Require(!Locked(hand) && Locked(other), $"in the attack: attacking hand locked {Locked(hand)}, other hand locked {Locked(other)}");
                skillType.SetValue(hand, null);
                Frames(2, all);
                Require(Locked(hand), "locked again after the attack");
            }
        });
        Row("Continue in the fight, ready from the save", () =>
        {
            var (giant, all) = Arena(ready: true);
            Quiet(all, giant.leftHand, giant.rightHand);
        });
        Row("what the scene does not concern", () =>
        {
            var (giant, all) = Arena();
            var hosts = Actor<Archer>(); var guests = Actor<Archer>();
            hosts.__uid = 71; guests.__uid = 72;
            AuthorizeBody(hosts, 71);
            var crowd = all.Concat(new Mob[] { hosts, guests }).ToArray();
            Frames(5, crowd);
            Call("KeepGuestOnly", guests); // an enemy of the guest's own fight, freed for good
            Frames(5, crowd);
            Require(Locked(hosts) && !Locked(guests), "fixture: one enemy of the host, one of the guest");
            try
            {
                lockCalls.Clear();
                intro = true; Frames(Second, crowd);
                Step(giant, Whole(11881)); Step(giant, Whole(11882)); intro = false;
                Frames(6 * Second, crowd);
                Require(Locked(hosts) && lockCalls.GetValueOrDefault(hosts) == 0, "native calls for an ordinary enemy: " + lockCalls.GetValueOrDefault(hosts));
                Require(!Locked(guests) && lockCalls.GetValueOrDefault(guests) == 0 && thoughts.GetValueOrDefault(guests) > 100, "the guest's own enemy was locked");
            }
            finally { Call("ForgetGuestOnly"); }
        });
        Row("the host's own Giant", () =>
        {
            Forget();
            var (giant, _) = Seats(); // his registry is gone, and so is everything the guest's side has remembered
            Call("ResetMobTrackingStateLocked");
            Field(typeof(NetNode), "_role").SetValue(net, NetRole.Host);
            giant.ready = false; Run(7903, 44, 51, giant);
            Step(giant, Whole(11881)); Step(giant, Whole(11882));
            Require(giant.ready && !Locked(giant.leftHand) && !Locked(giant.rightHand) && tracking.Locked.Count == 0 && lockCalls.Count == 0, "the host's hands stay free");
        });
        foreach (var (type, scene, counted, end) in OtherScenes) Row($"{type.Name} after {scene}", () =>
        {
            Forget();
            BeginMode("fight");
            var boss = (Boss)Make(type);
            boss.ready = false;
            Track(boss, 38);
            Frames(10, boss);
            Require(Locked(boss) && tracking.Locked.Contains(boss), "the waiting boss is locked");
            intro = counted; Frames(Second, boss);
            foreach (var step in end) Step(boss, step);
            Require(boss.ready && !Locked(boss), "the scene frees the boss");
            if (type == typeof(GardenerBoss))
            {
                Frames(3 * Second, boss);
                Require(!Locked(boss), "the scene still drives her");
            }
            intro = false;
            Quiet(new Mob[] { boss });
        });
    }
}
