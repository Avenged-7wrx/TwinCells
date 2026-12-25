using System;
using System.Linq;
using System.Linq.Expressions;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.tool.skill;
using dc.en.mob;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using HaxeProxy.Runtime;
using Entity = dc.Entity;
using Point = dc.tool.CPoint;

public static partial class BossReplicaOwnerChecks
{
    public static bool PinnedRoomIdentity(ref int __result)
    {
        __result = Generation;
        return false;
    }

    private static AmazonBase InlineServantFactory(Type kind, int classId, AmazonManager manager)
    {
        // Mob.create #5077 calls the inline closure, with no typed create to intercept.
        // #19412, #19413 and #19414 each construct the actor and call its native init.
        var actor = kind == typeof(AmazonSurvival) ? (AmazonBase)new AmazonSurvival(level, 4, 6, 27, 25, false) :
            kind == typeof(AmazonBrutal) ? new AmazonBrutal(level, 4, 6, 27, 25, false) : new AmazonTactic(level, 4, 6, 27, 25, false);
        actor.__uid = ++nextFixtureUid;
        actor._level = null;
        actor.visible = false;
        Call("Hook_Level_registerEntity", (Hook_Level.orig_registerEntity)((_, _) => Bucket(classId, actor)), level, actor);
        actor._level = level;
        // #7045:46-63 reads the first entry at 26020 before #7001 runs.
        actor.manager = (AmazonManager)Buckets[LighthouseClass].getDyn(0);
        Require(ReferenceEquals(actor.manager, manager), "native Servant constructor owner");
        actor.visible = true;

        void NativeBase(AmazonBase sister)
        {
            // AmazonBase.init calls Mob.init then registers the initialized sister with the manager.
            Init(sister);
            FinishNativeGraphics(sister);
            if (sister is AmazonSurvival calliope) manager.amazonSurvival = calliope;
            else if (sister is AmazonBrutal kleio) manager.amazonBrutal = kleio;
            else manager.amazonTactic = (AmazonTactic)sister;
        }

        // The same fixture can run against the fix 9 DLL. Its installed delegates
        // call AdmitInit before the native endpoint, on both concrete and base init.
        void BaseInit(AmazonBase sister)
        {
            if (RosterType.GetMethod("InitializeAmazonBase", Any) is { } hook)
                hook.CreateDelegate<Hook_AmazonBase.hook_init>()(NativeBase, sister);
            else if ((bool)Roster("AdmitInit", sister)!) NativeBase(sister);
        }

        if (actor is AmazonSurvival calliope)
        {
            if (RosterType.GetMethod("InitializeCalliope", Any) is { } hook)
                hook.CreateDelegate<Hook_AmazonSurvival.hook_init>()(BaseInit, calliope);
            else if ((bool)Roster("AdmitInit", calliope)!) BaseInit(calliope);
        }
        else if (actor is AmazonBrutal kleio)
        {
            if (RosterType.GetMethod("InitializeBrutal", Any) is { } hook)
                hook.CreateDelegate<Hook_AmazonBrutal.hook_init>()(BaseInit, kleio);
            else if ((bool)Roster("AdmitInit", kleio)!) BaseInit(kleio);
        }
        else BaseInit(actor);
        return actor;
    }

    private static void ReplayInlineServant(Type kind, int classId, bool recordBeforeIntro, bool rebuild)
    {
        BeginMode("existing client");
        initializations = 0;
        constructorTiers.Clear();
        var manager = Actor<AmazonManager>();
        Bucket(LighthouseClass, manager);
        var row = HostEntry(6810, kind, Sig(kind)) with { Activation = new(27, 25, true) };
        if (rebuild)
        {
            Set("currentLevel", null!);
            Set("s_levelIdentityReady", false);
            Set("s_levelIdentityToken", 0);
        }

        var local = InlineServantFactory(kind, classId, manager);
        bool readyAtFactory = local.initDone && local.spr != null && initializations == 1;
        bool heldAtFactory = local.visible && local.spr?.visible == true && ById(row.NetId) == null;
        if (rebuild)
        {
            level.entities = Buckets[classId];
            if (Call("RebuildMobArray", level) is not true) throw new Exception("fixture level did not commit");
        }

        var retained = (AmazonBase)Buckets[classId].getDyn(0);
        var scene = Blank<EnterLighthouse>();
        if (retained is AmazonSurvival calliope) scene.servanteSurvival = calliope;
        for (int i = 0; i < 135; i++)
        {
            Snap(row.NetId, row.Type, 71);
            Roster("OwnerInitialized");
            Later();
        }
        bool stateOnlyUnbound = ById(row.NetId) == null;
        if (recordBeforeIntro) { RegistryBatch(row); Snap(row.NetId, row.Type, 71); }

        // EnterLighthouse callback #12011 reads the retained actor's spr before get_anim/play.
        // The other sisters' intros also read their native actors from the level class bucket.
        var sceneActor = kind == typeof(AmazonSurvival) ? scene.servanteSurvival : retained;
        bool spriteAtIntro = sceneActor is { spr: not null, destroyed: false };
        bool indexedAtIntro = ReferenceEquals(ById(row.NetId), sceneActor);
        // The camera is on this sister. Entity.postUpdate (#905/87..101) projects
        // the native body visibility each frame of the 200 ms introduction.
        int drawn = 0;
        sceneActor.isOnScreen = true;
        sceneActor.isOutOfGame = false;
        for (int i = 0; i < 12; i++)
        {
            Later();
            if (sceneActor.spr is { } sprite && sprite.set_visible(sceneActor.visible && !sceneActor.isOutOfGame && sprite.alpha >= 0.03))
                drawn++;
        }

        if (!recordBeforeIntro) { RegistryBatch(row); Snap(row.NetId, row.Type, 71); }
        for (int i = 0; i < 5; i++) RegistryBatch(row);
        AmazonBase managerActor = kind == typeof(AmazonSurvival) ? manager.amazonSurvival :
            kind == typeof(AmazonBrutal) ? manager.amazonBrutal : manager.amazonTactic;
        bool admitted = ReferenceEquals(local, ById(row.NetId)) && ReferenceEquals(local, managerActor) &&
            ReferenceEquals(local, sceneActor) && local is { visible: true, destroyed: false, life: 71, spr.visible: true } &&
            initializations == 1 && constructions == 1;
        Check(readyAtFactory && heldAtFactory && stateOnlyUnbound && spriteAtIntro && drawn == 12 && indexedAtIntro == recordBeforeIntro && admitted,
            $"{kind.Name} record-{(recordBeforeIntro ? "before" : "after")}-intro rebuild={rebuild} factoryReady={readyAtFactory} " +
            $"nativeVisibleUnbound={heldAtFactory} stateOnlyUnbound={stateOnlyUnbound} spriteAtIntro={spriteAtIntro} drawable={drawn}/12 indexedAtIntro={indexedAtIntro} " +
            $"sameActorAfterFiveResends={admitted} initCount={initializations} ctorCount={constructions} hp={local.life}");
    }

    private static readonly Type[] Sisters = { typeof(AmazonBrutal), typeof(AmazonSurvival), typeof(AmazonTactic) };
    private static readonly int[] SisterClasses = { 38651, 17814, 52880 };

    private static (AmazonManager Manager, AmazonBase[] Local, NetNode.MobRegistryEntry[] Rows) LighthouseRoom(int cx = 0, int cy = 0)
    {
        var manager = Actor<AmazonManager>();
        manager.cx = cx;
        manager.cy = cy;
        Bucket(LighthouseClass, manager);
        var local = Sisters.Select((kind, i) => InlineServantFactory(kind, SisterClasses[i], manager)).ToArray();
        Bucket(91919, local);
        level.entities = Buckets[91919];
        Require(Call("RebuildMobArray", level) is true, "admit all three scene actors");
        var rows = Sisters.Select((kind, i) => HostEntry(6810 + i, kind, Sig(kind)) with { Activation = new(27,25,true) }).ToArray();
        return (manager, local, rows);
    }

    private static void ReplayFallingManager()
    {
        BeginMode("host");
        Field(typeof(NetNode), "_role").SetValue(net, NetRole.Host);
        Field(typeof(NetNode), "ID").SetValue(net, 1);
        var host = Actor<AmazonManager>();
        host.cx = 12;
        var actors = new AmazonBase[] { Actor<AmazonBrutal>(), Actor<AmazonSurvival>(), Actor<AmazonTactic>() };
        var encode = Method(Sync.Assembly.GetType("DeadCellsMultiplayerMod.MobWireCodec", true)!, "BuildMobRegistryLine")
            .CreateDelegate<Func<int, IReadOnlyList<NetNode.MobRegistryEntry>, string>>();
        var decode = Method(typeof(NetNode), "TryParseMobRegistryPayload").CreateDelegate<ParseRegistry>();
        NetNode.MobRegistryEntry[] Phase(int cy, int tier, int visible, int cx = 12)
        {
            host.cy = cy;
            host.cx = cx;
            var rows = actors.Select((a, i) =>
            {
                a.manager = host;
                a.brutalityTier = a.survivalTier = a.tacticTier = tier;
                a.trueLifeTier = 25;
                a.visible = (visible & (1 << i)) != 0;
                return (NetNode.MobRegistryEntry)Roster("Describe", HostEntry(6810 + i, Sisters[i], Sig(Sisters[i])), a)!;
            }).ToArray();
            string line = encode(Generation, rows);
            Require(decode(line[(line.IndexOf('|') + 1)..].TrimEnd(), out var decoded), "Lighthouse registry");
            return decoded.ToArray();
        }
        // Calliope, then Euterpe, then Kleio. Both clocks advance between publications.
        // The chase fire is the manager's attack: a hero with a force field pushes him aside, on each seat by another amount.
        var phases = new[] { Phase(19, 27, 2), Phase(203, 28, 6, 11), Phase(457, 29, 7, 2) };
        foreach (var (h, g, late) in new[] { (0, 1, false), (0, 10, false), (1, 0, false), (10, 1, false), (3, 3, false), (0, 1, true), (10, 0, true) })
        {
            var before = Phase(19, 27, 2, 124);
            var after = Phase(203, 28, 6, 124 - h);
            BeginMode("existing client");
            var (pushed, sisters, _) = LighthouseRoom(124, 85);
            if (!late) RegistryBatch(before);
            pushed.cx -= g;
            RegistryBatch(after);
            Later();
            int kept = sisters.Where((s, i) => !s.destroyed && ReferenceEquals(ById(after[i].NetId), s) && s.manager == pushed &&
                s.brutalityTier == 28).Count();
            Check(kept == 3 && constructions == 3 && onDies == 0,
                $"Lighthouse manager pushed host={h} guest={g} late={late}: sisters kept={kept} births={constructions} deaths={onDies}");
        }
        BeginMode("existing client");
        var (guest, local, _) = LighthouseRoom(12, 85);
        for (int p = 0; p < phases.Length; p++)
        {
            guest.cy = 85 + p * 211;
            guest.cx = 12 + p * 7;
            var rows = phases[p];
            RegistryBatch(rows);
            Later();
            bool bound = rows.Select((r, i) => r.BossOwner == phases[0][0].BossOwner &&
                ReferenceEquals(ById(r.NetId), local[i]) && local[i].manager == guest &&
                local[i].visible == r.Activation!.Value.Visible && local[i].brutalityTier == 27 + p).All(b => b);
            Check(bound && constructions == 3 && onDies == 0,
                $"Lighthouse phase={p+1} guest cy={guest.cy} marker={rows[0].BossOwner} original slots={bound} births={constructions}");
            if (!bound) return;
            // Scene flags are local inputs from #6891. An HP update alone
            // cannot prove the #7019 cutscene ran or actually unlocked a door.
            foreach (var sister in local)
            {
                sister.inFirstBossFight = p == 0;
                sister.inSecondBossFight = p == 1;
                sister.inThirdBossFight = p == 2;
            }
            int target = p == 1 ? 2 : 1;
            int hp = p < 2 ? 1 : 75;
            Snap(rows[target].NetId, rows[target].Type, hp);
            Check(local[target].life == hp && onDies == 0 && !local[target].onDieDone,
                $"Lighthouse phase={p+1} hp={local[target].life} callbacks={onDies} didTriggerDoor={local[target].didTriggerDoor} openedDoors={guest.openedDoors}");
        }
        // #7145 checks all three manager slots. #7163:187-204 guards the
        // openAndUnlock loop at 302. A duplicate terminal cannot advance it.
        int deaths = 0;
        foreach (var row in phases[^1])
        {
            Die(row.NetId, row.Type);
            Die(row.NetId, row.Type);
            Later();
            deaths++;
            var slots = new AmazonBase[] { guest.amazonBrutal, guest.amazonSurvival, guest.amazonTactic };
            bool unlock = slots.All(s => s == null || s.destroyed || s.life <= 0);
            Check(local.SequenceEqual(slots) && onDies == deaths && slots.Count(s => s.onDieDone) == deaths &&
                unlock == (deaths == 3), $"Lighthouse deaths={deaths} callbacks={onDies} doorEligible={unlock}");
        }
        RegistryBatch(phases[^1]);
        Check(constructions == 3 && local.All(s => s.life == 0) && onDies == 3, "no rebirth after the last Servant");
        Require(ReferenceEquals(Roster("Owner", phases[0][0]), guest), "one Lighthouse manager");
        var other = Actor<AmazonManager>();
        other.cx = 13;
        Bucket(LighthouseClass, other, guest);
        Check(Roster("Owner", phases[0][0]) == null, "two live Lighthouse managers must defer");
    }

    private static void ReplayStationaryManager()
    {
        BeginMode("existing client");
        var correct = Actor<DookuManager>();
        var other = Actor<DookuManager>();
        correct.cx = other.cx = 12;
        correct.cy = 19;
        other.cy = 85;
        var kind = typeof(dc.en.mob.boss.Dooku);
        var row = HostEntry(6820, kind, Sig(kind)) with { BossOwner = ~((12L << 32) | 19L) };
        Bucket(DraculaClass, other);
        bool deferred = Roster("Owner", row) == null;
        Bucket(DraculaClass, other, correct);
        Check(deferred && ReferenceEquals(Roster("Owner", row), correct),
            "Dracula still distinguishes two stationary managers at the same X by Y");
    }

    private static void ReplayDeadJoin(bool allDead, bool lateManager)
    {
        BeginMode("reconnect");
        var (manager, local, rows) = LighthouseRoom();
        manager.initDone = !lateManager;
        var dead = allDead ? rows.Select(r => r.NetId).ToHashSet() : new HashSet<int> { rows[1].NetId };
        Manifest(rows, deadIds: dead);
        manager.initDone = true;
        Roster("OwnerInitialized"); Later();
        foreach (var row in rows)
            if (!dead.Contains(row.NetId)) { Die(row.NetId, row.Type); Die(row.NetId, row.Type); }
        Manifest(rows, dead: true);
        for (int i = 0; i < 5; i++) RegistryBatch(rows);
        for (int i = 0; i < 180; i++) { frame++; Call("RunClientIncomingFrameConsume", net); }
        var retained = new AmazonBase[] { manager.amazonBrutal, manager.amazonSurvival, manager.amazonTactic };
        // AmazonManager.get_allAmazonsDefeated #7145 gates openAndUnlock in #7163.
        bool unlock = retained.All(s => s.life <= 0 || s.destroyed);
        Check(local.SequenceEqual(retained) && local.All(s => s.life == 0 && s.onDieDone) && unlock && onDies == 3,
            $"Lighthouse {(allDead ? "all-dead" : "one-dead")}-on-join lateManager={lateManager} hp={string.Join("/", retained.Select(s => s.life))} " +
            $"unlockBranch={unlock} callbacks={onDies} frames=180 staleResends=5");
    }

    private static void ReplayFirstTombstone()
    {
        BeginMode("existing client");
        Field(typeof(NetNode), "_role").SetValue(net, NetRole.Host);
        var host = Actor<AmazonSurvival>();
        var manager = Actor<AmazonManager>();
        var manifest = NewJoinType("MobManifest");
        WriteValue(manifest, "Generation", Generation);
        WriteValue(manifest, "Epoch", 1L);
        var store = NewJoinType("HostManifestStore");
        WriteValue(store, "Active", manifest);
        InsertContext("HostManifests", store);
        const int id = 6811;
        // The constructor registers before #7045 finds the manager. The
        // host asks for the ID again at onDie, before its first guest requests a snapshot.
        Fix("CaptureBirth", manifest, host, id, true, null);
        host.manager = manager;
        Fix("ObserveRuntimeBirth", host, id, true);
        Fix("ObserveRecordedDeath", id, Generation);
        host.destroyed = true;
        string payload = (string)Fix("BuildManifestSnapshot", net, 1L, 0L)!;
        var entry = Newtonsoft.Json.Linq.JObject.Parse(payload)["Entries"]!.Single();
        Check((bool)entry["Dead"]! && (long?)entry["BossOwner"] == -1, $"first host snapshot after Calliope death dead={entry["Dead"]} owner={entry["BossOwner"]}");
    }

    private static void ReplayTerminalBeforeFactory()
    {
        BeginMode("reconnect");
        var manager = Actor<AmazonManager>();
        Bucket(LighthouseClass, manager);
        var row = HostEntry(6811, typeof(AmazonSurvival), Sig(typeof(AmazonSurvival)));
        Die(row.NetId, row.Type);
        Manifest(new[] { row }, dead: true);
        Die(row.NetId, row.Type);
        bool noFabricatedActor = ById(row.NetId) == null && constructions == 0;
        var original = InlineServantFactory(typeof(AmazonSurvival), SisterClasses[1], manager);
        for (int i = 0; i < 5; i++) { RegistryBatch(row); Later(); }
        Check(noFabricatedActor && original.life == 0 && original.onDieDone && onDies == 1 && manager.amazonSurvival == original,
            $"death before factory, duplicate MOBDIE: originalHP={original.life} oneCallback={onDies == 1} noSyntheticActor={noFabricatedActor}");

        BeginMode("reconnect");
        var (_, locals, rows) = LighthouseRoom();
        var current = rows[1];
        var stale = HostEntry(current.NetId - 100, typeof(AmazonSurvival), current.Type);
        Manifest(new[] { stale, current }, deadIds: new HashSet<int> { stale.NetId });
        RegistryBatch(stale); Die(stale.NetId, stale.Type); Later();
        Check(onDies == 0 && locals[1].life == 80 && ReferenceEquals(locals[1], ById(current.NetId)),
            $"older dead birth before current live slot: currentHP={locals[1].life} callbacks={onDies}");
    }

    public static bool DetachedHookVisibility(dc.tool.HookChainSurvival __instance, bool __0, ref bool __result)
    {
        __instance.visible = __result = __0;
        return false;
    }

    private static void ReplayChainPresentation()
    {
        BeginMode("existing client");
        var (_, local, rows) = LighthouseRoom();
        var actor = (AmazonSurvival)local[1];
        actor.chainLeft = Blank<AmazonSurvivalChain>();
        actor.chainRight = Blank<AmazonSurvivalChain>();
        actor.chainLeft.chainSpriteBatch = Blank<dc.libs.heaps.slib.HSpriteBatch>();
        actor.chainRight.chainSpriteBatch = Blank<dc.libs.heaps.slib.HSpriteBatch>();
        actor.chainHookLeft = Blank<dc.tool.HookChainSurvival>();
        actor.chainHookRight = Blank<dc.tool.HookChainSurvival>();
        actor.chainHookRight.isBack = true;
        actor.isOutOfGame = false;
        actor.isOnScreen = true;
        RegistryBatch(rows);
        var update = RosterType.GetMethod("FixedUpdateCalliope", Any)?.CreateDelegate<Hook_AmazonSurvival.hook_fixedUpdate>();
        // #7077/1..47 rewrites both scroller batches every fixed tick. #7079
        // then shows their segment sprites. A segment can draw only inside a visible batch.
        Hook_AmazonSurvival.orig_fixedUpdate native = a =>
        {
            a.chainLeft.chainSpriteBatch.set_visible(a.chainHookRight.isBack);
            a.chainRight.chainSpriteBatch.set_visible(a.chainHookRight.isBack);
        };
        foreach (var (shown, retracted) in new[] { (false, true), (true, true), (true, false) })
        {
            actor.chainHookRight.isBack = retracted;
            RegistryBatch(rows[1] with { Activation = new(27,25,shown) });
            int drawn = 0, hooks = 0;
            for (int i = 0; i < 20; i++)
            {
                if (update == null) native(actor); else update(native, actor);
                if (actor.chainLeft.chainSpriteBatch.visible && actor.chainRight.chainSpriteBatch.visible) drawn++;
                if (actor.chainHookLeft.visible && actor.chainHookRight.visible) hooks++;
            }
            Check(drawn == (shown && retracted ? 20 : 0) && hooks == (shown ? 20 : 0) && actor.spr.visible == shown,
                $"Calliope hostVisible={shown} hookRetracted={retracted} body={actor.spr.visible} bothBatches={drawn}/20 bothHooks={hooks}/20");
        }
    }

    private static bool mobsEnabled = true;
    public static bool ReadLighthouseOption(ref bool __result) { __result = mobsEnabled; return false; }
    public static bool WriteLighthouseOption(bool __0) { mobsEnabled = __0; return false; }

    private static void ReplayDisabledRoom(bool offAtEntry, bool alreadyPublished)
    {
        BeginMode("existing client");
        mobsEnabled = !offAtEntry;
        var (manager, local, rows) = LighthouseRoom();
        if (alreadyPublished) RegistryBatch(rows.Select(r => r with { Activation = new(27,25,false) }).ToArray());
        if (!offAtEntry)
        {
            var menu = Sync.Assembly.GetType("DeadCellsMultiplayerMod.SettingsUI", false) ??
                Sync.Assembly.GetTypes().Single(t => t.Name == "SettingsUI");
            Method(menu, "ToggleMobsSyncSetting").Invoke(RuntimeHelpers.GetUninitializedObject(menu), null);
        }
        // A delayed join and a registry resend can arrive after the local toggle.
        // Neither may take ownership of the native encounter or apply Calliope's death.
        Manifest(rows, deadIds: new HashSet<int> { rows[1].NetId });
        publications = rows.ToList();
        var receiver = RuntimeHelpers.GetUninitializedObject(Sync);
        for (int i = 0; i < 60; i++) Method(Sync, "OnFrameUpdateCore").Invoke(receiver, new object[] { 1.0 / 60 });
        var living = local.Count(s => s.initDone && !s.destroyed && !s.onDieDone && s.life > 0 && s.visible);
        bool unbound = rows.All(row => ById(row.NetId) == null);
        Check(!mobsEnabled && living == 3 && unbound && onDies == 0 && manager.amazonSurvival == local[1] && manager.amazonBrutal == local[0] &&
            manager.amazonTactic == local[2] && Sisters.Select((_, i) => Buckets[SisterClasses[i]].getDyn(0)).SequenceEqual(local),
            $"Lighthouse sync-off atEntry={offAtEntry} afterPublication={alreadyPublished} livingVisibleNative={living}/3 delayedManifestAndRegistry=True unbound={unbound} callbacks={onDies} frames=60");
        mobsEnabled = true;
    }

    private static void CheckIdleFrameAllocations()
    {
        BeginMode("existing client");
        Hooks.Unpatch(Method(typeof(NetNode), "TryConsumeMobRegistry"), Method(typeof(BossReplicaOwnerChecks), nameof(Registry)));
        var consume = Method(Sync, "RunClientIncomingFrameConsume").CreateDelegate<Action<NetNode>>();
        for (int i = 1; i <= 1800; i++) { frame = i; consume(net); }

        Set("s_diagLastPerfFlushFrame", 0.0);
        const int frames = 1800;
        long bytes = 0, peak = 0;
        int allocating = 0;
        for (int i = 1; i <= frames; i++)
        {
            frame = i;
            long before = GC.GetAllocatedBytesForCurrentThread();
            consume(net);
            long delta = GC.GetAllocatedBytesForCurrentThread() - before;
            bytes += delta;
            peak = Math.Max(peak, delta);
            if (delta > 0) allocating++;
        }
        Check(bytes == 0, $"non-probe idle client consume frames={frames} bytes={bytes} peakBytes={peak} allocatingFrames={allocating}");
    }

    public static bool CompleteFixtureDeath(Mob __instance)
    {
        var death = Method(Sync, "Hook_Mob_onDie").CreateDelegate<Hook_Mob.hook_onDie>();
        death(m => ReviewDeath(m), __instance);
        return false;
    }

    private static void RejoinFixtureRoom()
    {
        Call("ClearTrackingForLevelChange");
        Reset();
        StartFixtureConnection();
    }

    private static void ReplayWitnessedDeath()
    {
        foreach (var declaring in Sisters.Append(typeof(Archer)).Select(t => Method(t,"onDie").DeclaringType!).Distinct())
        {
            var target = Method(declaring, "onDie");
            Hooks.Unpatch(target, Method(typeof(BossReplicaOwnerChecks), nameof(ReviewDeath)));
            Patch(target, nameof(CompleteFixtureDeath));
        }
        const string run = "same-host-rebuilt-world";
        BeginMode("existing client");
        var (_, old, rows) = LighthouseRoom();
        Manifest(rows, run: run);
        Terminal(rows[1]);
        Require(onDies == 1 && old[1].onDieDone && (bool)Fix("ConfirmedDead", Generation, rows[1].NetId)!, "witness Calliope");
        RejoinFixtureRoom();
        var (manager, rebuilt, _) = LighthouseRoom();
        Manifest(rows, deadIds: new HashSet<int>{rows[1].NetId}, run: run);
        Terminal(rows[0]); Terminal(rows[2]);
        Manifest(rows, dead: true, run: run);
        Terminal(rows[1]);
        for (int i = 0; i < 5; i++) RegistryBatch(rows);
        for (int i = 0; i < 180; i++) { frame++; Call("RunClientIncomingFrameConsume", net); }
        Check(manager.amazonSurvival == rebuilt[1] && !ReferenceEquals(old[1], rebuilt[1]) &&
            rebuilt.All(s => s.life == 0 && (s.destroyed || s.onDieDone)) && onDies == 3,
            $"same-run rebuilt Lighthouse HP={string.Join("/",rebuilt.Select(s=>s.life))} total death callbacks={onDies}");

        RejoinFixtureRoom();
        var lateManager = Actor<AmazonManager>();
        Bucket(LighthouseClass, lateManager);
        Manifest(rows, dead: true, run: run);
        var lateSisters = Sisters.Select((kind, i) => InlineServantFactory(kind, SisterClasses[i], lateManager)).ToArray();
        for (int i = 0; i < 180; i++)
        {
            frame++;
            // These simulated 60 Hz frames run without sleeping. Advance the 100 ms retry deadline.
            if (i % 6 == 5) Set("s_nextOwnedReplicaRetry", 0L);
            Call("RunClientIncomingFrameConsume", net);
        }
        Check(lateSisters.All(s => s.life == 0 && (s.destroyed || s.onDieDone)) && onDies == 3,
            $"same-run factory after completed snapshot HP={string.Join("/",lateSisters.Select(s=>s.life))} total death callbacks={onDies}");

        Archer MakeArcher(bool rebuild)
        {
            var archer = Actor<Archer>();
            archer.__uid = ++nextFixtureUid;
            archer.visible = archer.isOnScreen = true;
            archer.isOutOfGame = false;
            itemKind = "Archer"; archer.type = ItemName; archer.cx = 4; archer.cy = 6;
            Call("ObserveMobRegistrationLocked", level, archer);
            if (rebuild)
            {
                Bucket(91919, archer); level.entities = Buckets[91919];
                Require(Call("RebuildMobArray", level) is true, "commit rebuilt Archer room");
            }
            return archer;
        }
        Call("ResetForFullGameDispose", "independent Archer fixture");
        BeginMode("existing client");
        var first = MakeArcher(true);
        var row = HostEntry(820, typeof(Archer), Sig(typeof(Archer)), (NetNode.MobSpawn)Call("PublishedSpawn", first)!);
        Manifest(new[]{row}, run: run);
        Require(ReferenceEquals(first, ById(row.NetId)) && first.life == 80 && onDies == 0,
            $"live Archer bound={ReferenceEquals(first,ById(row.NetId))} hp={first.life} callbacks={onDies}");
        Terminal(row);
        Require(first.onDieDone && onDies == 1 && (bool)Fix("ConfirmedDead", Generation, row.NetId)!,
            $"witness Archer hp={first.life} done={first.onDieDone} callbacks={onDies} spawn={row.Spawn}");
        foreach (bool lateFactory in new[]{false,true})
        {
            RejoinFixtureRoom();
            var native = lateFactory ? null : MakeArcher(true);
            Manifest(new[]{row}, dead: true, run: run);
            native ??= MakeArcher(false);
            Later();
            Check(native.life == 0 && (native.destroyed || native.onDieDone) && onDies == 1,
                $"witnessed Archer factory after snapshot={lateFactory} HP={native.life} callbacks={onDies}");
        }
    }

    private static void ReplayDisabledEncounters()
    {
        BeginMode("late join");
        var beholder = Actor<dc.en.mob.boss.Beholder>();
        var arena = Sync.Assembly.GetType("DeadCellsMultiplayerMod.Mobs.Bosses.BeholderArenaSync", true)!;
        var canBeHit = Method(arena, "Hook_Beholder_canBeHitBy").CreateDelegate<dc.en.mob.boss.Hook_Beholder.hook_canBeHitBy>();
        foreach (bool hostVulnerable in new[]{false,true})
        {
            mobsEnabled = true;
            Method(arena,"ApplyState").Invoke(null, new object?[]{beholder,hostVulnerable,null});
            dc.en.mob.boss.Hook_Beholder.orig_canBeHitBy native = (_, _) => !hostVulnerable;
            bool synced = canBeHit(native, beholder, Hero);
            mobsEnabled = false;
            bool local = canBeHit(native, beholder, Hero);
            Check(synced == hostVulnerable && local == !hostVulnerable,
                $"Conjunctivius hit permission before/after disabling sync={synced}/{local} host={hostVulnerable}");
        }
        mobsEnabled = false;
        var giant = Actor<dc.en.mob.boss.Giant>();
        var parts = GiantShells(giant, new[]{typeof(dc.en.mob.boss.giant.Hand),typeof(dc.en.mob.boss.giant.Hand),typeof(dc.en.mob.boss.giant.Eye)});
        var wave = Method(RosterType,"CreateTentacles").CreateDelegate<dc.en.mob.boss.Hook_Beholder.hook_createTentacles>();
        int spawned = 0;
        wave((_, count, _) => spawned += count, beholder, 3, true);
        var manager = Actor<DookuManager>(); Bucket(DraculaClass, manager);
        var forms = new[]{CinematicFactory(typeof(dc.en.mob.boss.Dooku),manager,27,25), CinematicFactory(typeof(dc.en.mob.boss.DookuBeast),manager,27,25)};
        var receiver = RuntimeHelpers.GetUninitializedObject(Sync);
        for (int i = 0; i < 60; i++) Method(Sync,"OnFrameUpdateCore").Invoke(receiver,new object[]{1.0/60});
        // Drive the local reveal and camera entry after the authored hidden intro.
        foreach (var form in forms) { form.visible = form.isOnScreen = true; form.isOutOfGame = false; }
        Check(spawned == 3 && parts.All(Active) && forms.All(m => m.initDone && m.spr != null && Active(m)),
            $"sync off native wave={spawned}/3 Giant={parts.Count(Active)}/3 Dracula after reveal={forms.Count(Active)}/2");
        var rewardTypes = new[]{typeof(dc.en.mob.boss.KingsHand),typeof(dc.en.mob.boss.KingsHand),typeof(dc.en.mob.boss.death.Death),typeof(dc.en.mob.boss.DookuBeast)};
        for (int i = 0; i < rewardTypes.Length; i++)
        {
            char reward = "WTCV"[i];
            var row = HostEntry(830+i, rewardTypes[i], Sig(rewardTypes[i]));
            Manifest(new[]{row}, dead: true, reward: reward);
            Manifest(new[]{row}, dead: true, reward: reward);
            Check(grants.Count(m => m == reward) == 1 && onDies == 0, $"sync off snapshot-only reward {reward} grants={grants.Count(m=>m==reward)}");
        }
        mobsEnabled = true;
    }

    private static void CheckTerminalSnapshotAllocations()
    {
        var method = Method(Fixes, "ApplyJoinManifest");
        var joinArg = Expression.Parameter(typeof(object));
        var call = Expression.Call(method, Expression.Convert(joinArg, method.GetParameters()[0].ParameterType));
        var apply = Expression.Lambda<Action<object>>(call, joinArg).Compile();
        var bytes = new long[61];
        bool completed = true;
        for (int i = -18; i < bytes.Length; i++)
        {
            BeginMode("existing client");
            var (manager, _, rows) = LighthouseRoom();
            var join = PrepareFixtureManifest(rows, false, 61, default, null, new HashSet<int>{rows[1].NetId});
            var manifest = Field(join.GetType(), "Manifest").GetValue(join)!;
            var entries = (System.Collections.IList)Field(manifest.GetType(), "Entries").GetValue(manifest)!;
            for (int n = 0; n < rows.Length; n++)
                WriteValue(entries[n]!, "State", "bb:1.bid:" + (rows[n].NetId + 1));
            long before = GC.GetAllocatedBytesForCurrentThread();
            apply(join);
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            if (i >= 0) bytes[i] = used;
            completed &= manager.amazonSurvival.life == 0 && manager.amazonSurvival.onDieDone && onDies == 1;
            completed &= (bool)Field(join.GetType(), "ManifestApplied").GetValue(join)!;
        }
        Array.Sort(bytes);
        long median = bytes[bytes.Length / 2];
        // The archived fix 10 budget is 5,872 B for a three-Servant, one-dead snapshot.
        // Measure the receiver alone, after native actors, wire fields and the run are ready.
        Check(completed && median <= 5872, $"one-dead snapshot completed={completed} medianBytes={median} budgetBytes=5872");
    }

    private sealed class JoinSink : Serilog.Core.ILogEventSink
    {
        internal readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent e) => Lines.Add(e.RenderMessage());
    }

    private static int joinReplicas;
    private static Zombie JoinZombie(int x)
    {
        var mob = Actor<Zombie>();
        mob.__uid = ++nextFixtureUid;
        mob.visible = mob.isOnScreen = true;
        itemKind = "Zombie";
        mob.type = ItemName;
        mob.cx = x;
        mob.cy = 6;
        return mob;
    }

    public static bool JoinReplica(double __1, ref bool __3, ref Mob __result)
    {
        joinReplicas++;
        __3 = false;
        __result = JoinZombie((int)(__1 / 24));
        return false;
    }

    private static void ReplayMissingOrigins()
    {
        var sink = new JoinSink();
        var previous = Serilog.Log.Logger;
        using var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        Serilog.Log.Logger = logger;
        Patch(Sync, "CreateClientMobReplica", nameof(JoinReplica));
        var tracked = (List<Mob>)Field(Sync, "trackedMobs").GetValue(null)!;
        var sig = Sig(typeof(Zombie));
        void Start()
        {
            Call("ResetForFullGameDispose", "independent join");
            BeginMode("existing client");
            Set("s_nextBindDiagnostic", 0L);
            joinReplicas = 0;
            sink.Lines.Clear();
        }
        void Rebuild(params Mob[] mobs)
        {
            Bucket(91919, mobs);
            level.entities = Buckets[91919];
            Require(Call("RebuildMobArray", level) is true && tracked.Count == mobs.Length, "commit local mobs");
        }
        NetNode.MobSpawn SpawnOf(Mob mob) => (NetNode.MobSpawn)Call("PublishedSpawn", mob)!;
        NetNode.MobRegistryEntry Row(int id, int x, NetNode.MobSpawn spawn) => new(id, Generation, sig, x * 24, 144, spawn);
        string Summary() => sink.Lines.Last(s => s.Contains("Bound full mob snapshot"));
        try
        {
            foreach (int test in new[] { 1, 2, 6, 7 })
            {
                Start();
                var a = JoinZombie(4);
                var b = JoinZombie(8);
                if (test != 2)
                    foreach (var m in new[] { a, b }) Call("ObserveMobRegistrationLocked", level, m);
                Rebuild(a,b);
                var one = SpawnOf(a);
                var two = SpawnOf(b);
                Require(test == 2 ? one == default && two == default : one.Flags == 1 && two.Flags == 1 && one != two,
                    $"case {test} registration {one} {two}");
                if (test is 1 or 6)
                {
                    Call("ObserveMobRegistrationLocked", Blank<Level>(), JoinZombie(13));
                    Rebuild(a,b);
                    Require(SpawnOf(a) == default && SpawnOf(b) == default, "branch cleared both keys");
                }
                // Case 7 isolates a host without keys and a guest with a complete index.
                Manifest(new[]{ Row(1,4,test == 7 ? default : one), Row(2,8,test == 7 ? default : two) },
                    deadIds: test == 6 ? new HashSet<int>{1} : null);
                int count = tracked.Count;
                bool waiting = sink.Lines.Any(s => s.Contains("await-native-attach"));
                string counters = test == 7 ? "known=0 origins=2 nativeBySpawn=2 originCurrent=True" :
                    $"known={(test == 2 ? 0 : 2)} origins=0 nativeBySpawn=0 originCurrent=False";
                bool measured = sink.Lines.Any(s => s.Contains("join start firstId=1 " + counters));
                bool local = (test == 6 ? onDies == 1 && a.onDieDone && count == 1 :
                    ReferenceEquals(ById(1),a) && count == 2) && ReferenceEquals(ById(2),b);
                Die(1,sig);
                bool died = a.onDieDone && a.life == 0 && onDies == 1 && tracked.Count == 1 &&
                    ReferenceEquals(tracked[0], b) && b.life == 80 && !b.onDieDone;
                Check(local && died && measured && !waiting && joinReplicas == 0 && Summary().Contains(" spatial=2 replicas=0"),
                    $"join case={test} local={local} tracked={count} built={joinReplicas} await={waiting} death={died} callbacks={onDies} left={tracked.Count} counters={measured} {Summary()}");
            }

            Start();
            var exact = JoinZombie(4);
            Call("ObserveMobRegistrationLocked", level, exact);
            Rebuild(exact);
            var key = SpawnOf(exact);
            Manifest(new[]{ Row(2,5,key with { X=5 }), Row(1,4,key) });
            Check(ReferenceEquals(ById(1),exact) && ById(2) is Zombie && !ReferenceEquals(ById(2),exact) &&
                joinReplicas == 1 && Summary().Contains(" spatial=0 replicas=1"), $"join case=3 reserved later identity built={joinReplicas} {Summary()}");

            Start();
            var ambiguous = JoinZombie(4);
            Rebuild(ambiguous);
            Manifest(new[]{ Row(1,4,key), Row(2,5,key) });
            Check((bool)Call("AmbiguousBirth",1)! && ById(1) is Zombie && !Map("MobToId").Contains(ambiguous) &&
                joinReplicas == 2 && Summary().Contains(" spatial=0 replicas=2"), $"join case=4 ambiguous built={joinReplicas} {Summary()}");
            Start();
            var conflict = JoinZombie(4);
            Rebuild(conflict);
            Manifest(new[]{ Row(1,4,key with { Flags=32 }) });
            Check(!Map("MobToId").Contains(conflict) && joinReplicas == 1 && Summary().Contains(" spatial=0 replicas=1"),
                $"join case=4b explicit conflict built={joinReplicas} {Summary()}");

            Start();
            var part = Actor<dc.en.mob.boss.BeholderTtcl>();
            part.__uid = ++nextFixtureUid;
            part.cx = 4;
            part.cy = 6;
            tracked.Add(part);
            Map("trackedMobIndices")[part] = 0;
            Manifest(new[]{ HostEntry(1,part.GetType(),Sig(part.GetType())) });
            Check(!Map("MobToId").Contains(part) && joinReplicas == 0 && Summary().Contains(" spatial=0 replicas=0"),
                $"join case=5 part awaiting owner built={joinReplicas} {Summary()}");

            void Twins(string name, bool fresh, double[] x, int y, bool neighbor = false, bool dead = false, bool wipe = false)
            {
                Start();
                // Use the real origin index and publisher, including the conflict marker.
                // Reverse the local order so array indices cannot stand in for host IDs.
                var positions = neighbor ? x.Append(x[0] + 50).ToArray() : x;
                var natives = positions.Select(px =>
                {
                    var m = JoinZombie((int)(px / 24));
                    m.xr = px / 24 - m.cx;
                    m.cy = y / 24;
                    if (fresh) Call("ObserveMobRegistrationLocked", level, m);
                    return m;
                }).ToArray();
                Rebuild(natives.Reverse().ToArray());
                var rows = natives.Select((m, i) => new NetNode.MobRegistryEntry(34 + 3*i, Generation, sig,
                    positions[i], y, SpawnOf(m))).ToArray();
                Require(rows.Take(x.Length).All(r => fresh ? r.Spawn.Flags == 32 && r.Spawn == rows[0].Spawn :
                    r.Spawn == default), "twin publication " + name);
                if (wipe)
                {
                    Call("ObserveMobRegistrationLocked", Blank<Level>(), JoinZombie(13));
                    Rebuild(natives);
                    Require(natives.All(m => SpawnOf(m) == default), "branch cleared the twin index");
                }
                var id = rows[0].NetId;
                Manifest(rows, deadIds: dead ? new HashSet<int>{id} : null);
                var count = tracked.Count;
                var living = rows.Skip(dead ? 1 : 0).ToArray();
                bool local = count == living.Length && living.All(r => ById(r.NetId) is { } m &&
                    natives.Contains(m) && tracked.Contains(m) && (int)Map("MobToId")[m]! == r.NetId &&
                    m.life == 80 && !m.onDieDone) && (!neighbor || ReferenceEquals(ById(rows[^1].NetId), natives[^1]));
                var victim = dead ? natives.FirstOrDefault(m => m.onDieDone) : ById(id);
                int callbacks = onDies;
                if (!dead) Snap(id, sig, 45);
                bool state = dead || victim?.life == 45 && natives.All(m => m == victim || m.life == 80);
                Die(id, sig);
                Die(id, sig);
                bool removed = callbacks == (dead ? 1 : 0) && onDies == 1 && tracked.Count == rows.Length - 1 &&
                    victim != null && victim.onDieDone && victim.life == 0 && natives.Contains(victim) && !tracked.Contains(victim) &&
                    rows.Skip(1).All(r => ById(r.NetId) is { } m && tracked.Contains(m) && m.life == 80 && !m.onDieDone);
                Check(local && state && removed && joinReplicas == 0 && !sink.Lines.Any(s => s.Contains("await-native-attach")) &&
                    Summary().Contains($"bound={rows.Length} ") && Summary().Contains(" replicas=0"),
                    $"twins {name} fresh={fresh} flags={rows[0].Spawn.Flags} local={local} tracked={count} built={joinReplicas} " +
                    $"state={state} removed={removed} callbacks={callbacks}->{onDies} left={tracked.Count} {Summary()}");
            }
            foreach (bool fresh in new[] { true, false })
            {
                Twins("pair", fresh, new[] { 2702.9, 2704.4 }, 1968);
                Twins("triple", fresh, new[] { 3777.1, 3776.9, 3777.1 }, 1344);
                Twins("neighbor", fresh, new[] { 3136d, 3129d }, 2376, neighbor: true);
                Twins("dead", fresh, new[] { 4641d, 4640d }, 144, dead: true);
                Twins("identical", fresh, new[] { 3824d, 3824d }, 144);
            }
            Twins("branch", true, new[] { 3829d, 3824d }, 144, wipe: true);

            Start();
            var claimed = JoinZombie(4);
            Call("ObserveMobRegistrationLocked", level, claimed);
            Rebuild(claimed);
            var claimedKey = SpawnOf(claimed);
            Manifest(new[]{ Row(3,4,default), Row(4,4,claimedKey) });
            Check(ReferenceEquals(ById(4),claimed) && !ReferenceEquals(ById(3),claimed) && joinReplicas == 1,
                $"join same-position later exact identity built={joinReplicas} {Summary()}");

            Start();
            var far = new[] { JoinZombie(6), JoinZombie(6) };
            Rebuild(far);
            Manifest(new[]{ Row(1,4,default), Row(2,4,default) });
            Check(far.All(m => !Map("MobToId").Contains(m)) && joinReplicas == 2,
                $"join distant tie still refused built={joinReplicas} {Summary()}");
        }
        finally
        {
            Hooks.Unpatch(Method(Sync,"CreateClientMobReplica"), Method(typeof(BossReplicaOwnerChecks),nameof(JoinReplica)));
            Serilog.Log.Logger = previous;
        }
    }

    public static void CheckFactoryOrdering()
    {
        InstallActivationFixture();
        Fields(typeof(Level), "entities");
        Fields(typeof(dc.tool.Chain), "chainSpriteBatch");
        Fields(typeof(dc.tool.HookChainSurvival), "isBack", "visible");
        Patch(typeof(dc.tool.HookChainSurvival).GetMethods(Any).Single(m => m.Name == "set_visible" && m.ReturnType == typeof(bool)),
            nameof(DetachedHookVisibility));
        var setting = Sync.Assembly.GetType("DeadCellsMultiplayerMod.MultiplayerSettingsStorage", true)!.GetProperty("EnableMobsSync", Any)!;
        Patch(setting.GetMethod!, nameof(ReadLighthouseOption));
        Patch(setting.SetMethod!, nameof(WriteLighthouseOption));
        Patch(Sync, "ComputeLevelIdentityToken", nameof(PinnedRoomIdentity));
        foreach (bool recordBeforeIntro in new[] { false, true })
        {
            ReplayInlineServant(typeof(AmazonSurvival), 17814, recordBeforeIntro, rebuild: false);
            ReplayInlineServant(typeof(AmazonSurvival), 17814, recordBeforeIntro, rebuild: true);
            ReplayInlineServant(typeof(AmazonBrutal), 38651, recordBeforeIntro, rebuild: true);
            ReplayInlineServant(typeof(AmazonTactic), 52880, recordBeforeIntro, rebuild: true);
        }
        ReplayDeadJoin(allDead: false, lateManager: false);
        ReplayDeadJoin(allDead: true, lateManager: false);
        ReplayDeadJoin(allDead: true, lateManager: true);
        ReplayFallingManager();
        ReplayRetreats();
        ReplayStationaryManager();
        ReplayFirstTombstone();
        ReplayTerminalBeforeFactory();
        ReplayChainPresentation();
        ReplayDisabledRoom(offAtEntry: true, alreadyPublished: false);
        ReplayDisabledRoom(offAtEntry: false, alreadyPublished: false);
        ReplayDisabledRoom(offAtEntry: false, alreadyPublished: true);
        ReplayDisabledEncounters();
        ReplayWitnessedDeath();
        CheckTerminalSnapshotAllocations();
        CheckIdleFrameAllocations();
        ReplayMissingOrigins();
        ReplayFailedSlots();
        Console.WriteLine($"BOSS FACTORY ORDERING {(failed == 0 ? "PASS" : "FAIL")} {passed}/{passed + failed}");
        if (failed != 0) throw new Exception($"{failed} boss factory or idle allocation checks failed");
    }
}

// Only native endpoints are detached. Use the actual host presence encoder,
// registry binding, ordered state receiver, health and attack replay scopes.
public static partial class BossReplicaOwnerChecks
{
    static ArrayObj? affectTable, chargingSkills;
    static OldMobSkill? chargingShot;
    static ArrayObj[] affectLists = Array.Empty<ArrayObj>();
    static bool ReadAffectOrEntity(ArrayObj __instance, int __0, ref object __result)
    {
        if (ReferenceEquals(__instance, chargingSkills)) { __result=chargingShot!; return false; }
        if (!ReferenceEquals(__instance, affectTable)) return At(__instance, __0, ref __result);
        __result = affectLists[__0];
        return false;
    }
    static bool hasSpot;
    static int retreats;
    static readonly Queue<Action> scene = new();
    static readonly HashSet<AmazonBase> down = new();
    static readonly bool[] locks = new bool[5];
    static bool AffectTable(ref ArrayObj __result) { __result = affectTable!; return false; }
    static bool Spot(ref dc.level.Marker __result)
    { __result = hasSpot ? Blank<dc.level.Marker>() : null!; return false; }
    static bool SpotName(ref dc.String __result) { __result = Blank<dc.String>(); return false; }
    static bool Attacks(ref _AttackUtils __result) { __result = Blank<_AttackUtils>(); return false; }
    static bool SceneAttack(ref HlFunc<AttackData, Entity, object, int?> __result)
    {
        __result = (hero, damage, _) => {
            Require(hero == Hero && Convert.ToDouble(damage) == 0, "no damage replay");
            return Blank<AttackData>();
        };
        return false;
    }
    static bool NewPoint(Point __instance, int __0, int __1)
    { __instance.cx = __0; __instance.cy = __1; return false; }
    static void SetPrevent(AmazonBase a, bool value)
    {
        if (a is AmazonSurvival s) s.tryToPreventDeathBool = value;
        else ((AmazonTactic)a).tryToPreventDeathBool = value;
    }
    static bool NativeRetreat(AmazonBase __instance, AttackData __0, ref bool __result)
    {
        var a = __instance;
        Require(__0 != null && a.cd != null && a.manager != null && arena && a.life == 1, "#1070/#7031 live boss");
        retreats++;
        SetPrevent(a, true);
        AmazonBase partner = a is AmazonSurvival ? a.manager.amazonTactic : a.manager.amazonSurvival;
        // #7081:107-485 / #7266:107-438. The first sister down in room
        // two jumps behind the door, sets cd -1746927616 and stays alive.
        if (a.inSecondBossFight && partner.life > 0 && !partner.destroyed &&
            !down.Contains(partner) && (a is AmazonTactic || partner.didIntroduce))
        {
            if (!hasSpot) throw new NullReferenceException("behindDoor.cx");
            a.teleportTo ??= new Point(18, 19);
            down.Add(a);
            a.inSecondBossFight = false;
            SetPrevent(a, false);
            __result = false;
            return false;
        }
        // #27205/#27219/#27223 and #27318/#27323 are deferred, in order.
        scene.Enqueue(() => a.life = a.maxLife);
        void End(AmazonBase owner)
        {
            owner.didTriggerDoor = true;
            owner.manager.openedDoors = true;
            for (int i = 0; i < locks.Length; i++) locks[i] = false; // #7019 -> #8873
            owner.inFirstBossFight = owner.inSecondBossFight = false;
            SetPrevent(owner, false);
        }
        scene.Enqueue(() => End(a));
        if (down.Remove(partner)) scene.Enqueue(() => End(partner));
        __result = a is AmazonSurvival;
        return false;
    }

    // Construction has completed and the manager already points at the new
    // body when the last native placement fails. Discard must not leave it there.
    private static Mob? failedPlacement;
    private static void FailPlacement(Entity __instance)
    {
        if (__instance is AmazonSurvival a && ReferenceEquals(a.manager.amazonSurvival, a) ||
            __instance is dc.en.mob.boss.DookuBeast b && ReferenceEquals(b.manager.dookuBeast, b))
        {
            failedPlacement = (Mob)__instance;
            throw new InvalidOperationException("detached position failure after slot write");
        }
    }

    private static void ReplayFailedSlots()
    {
        var place = Method(typeof(Entity), "setPosPixel");
        var fail = Method(typeof(BossReplicaOwnerChecks), nameof(FailPlacement));
        Hooks.Patch(place, prefix: new HarmonyLib.HarmonyMethod(fail) { priority = HarmonyLib.Priority.First });
        try
        {
            BeginMode("existing client");
            var manager = Actor<AmazonManager>();
            Bucket(LighthouseClass, manager);
            var prior = manager.amazonSurvival = Actor<AmazonSurvival>();
            prior.manager = manager;
            prior.destroyed = true;
            failedPlacement = null;
            var result = SpawnType(typeof(AmazonSurvival));
            Check(result == null && failedPlacement is { destroyed: true } && ReferenceEquals(prior, manager.amazonSurvival),
                "W1 failed placement restores the previous Servant slot");

            BeginMode("existing client");
            var other = Actor<DookuManager>();
            Bucket(DraculaClass, other);
            failedPlacement = null;
            result = SpawnType(typeof(dc.en.mob.boss.DookuBeast));
            Check(result == null && failedPlacement is { destroyed: true } && other.dookuBeast == null,
                "W1 failed placement restores an empty DookuBeast slot");
        }
        finally { Hooks.Unpatch(place, fail); }
    }

    static readonly Dictionary<dc.String,string> nativeNames = new(ReferenceEqualityComparer.Instance);
    static dc.String NameInGame(string name)
    {
        var key = Blank<dc.String>();
        nativeNames.Add(key, name);
        return key;
    }
    static bool ReadName(object __instance, ref string __result)
    {
        if (__instance is not dc.String key || !nativeNames.TryGetValue(key, out string? text)) return true;
        __result = text;
        return false;
    }
    static dc.level.Room[] rooms = Array.Empty<dc.level.Room>();
    static bool ArenaAt(int __0, ref dc.level.Room __result)
    {
        __result = __0 >= 10 && __0 < 40 ? rooms[__0 / 10 - 1] : room;
        return false;
    }
    static void NativeOpen(BossDoor door, Ref<int> duration)
    {
        Method(Sync,"Hook_BossDoor_openAndUnlock").CreateDelegate<Hook_BossDoor.hook_openAndUnlock>()(
            (d,_)=>d.locked=d._closed=false,door,duration);
    }
    static IEnumerable<HarmonyLib.CodeInstruction> StubDoor(IEnumerable<HarmonyLib.CodeInstruction> code)
    {
        var open=typeof(BossDoor).GetMethod("openAndUnlock",Any,null,new[]{typeof(Ref<int>)},null)!;
        bool found=false;
        foreach(var instruction in code)
        {
            if (Equals(instruction.operand,open))
            {
                found=true;
                instruction.opcode=System.Reflection.Emit.OpCodes.Call;
                instruction.operand=Method(typeof(BossReplicaOwnerChecks),nameof(NativeOpen));
            }
            yield return instruction;
        }
        Require(found,"#8873 call");
    }
    static string? notice;
    static bool CaptureNotice(string __0) { notice = __0; return false; }

    static void SetWorld(bool host, int epoch)
    {
        string run = new Guid(1,0,0,new byte[8]).ToString("N");
        var state = NewJoinType("WireState");
        var authority = NewJoinType("WireAuthority");
        WriteValue(authority,"RunNonce",run);
        WriteValue(authority,"Epoch",(long)epoch);
        WriteValue(authority,"Generation",Generation);
        WriteValue(authority,"Floor",1);
        WriteValue(authority,"Level","Lighthouse");
        if (host) WriteValue(state,"Host",authority);
        else
        {
            WriteValue(state,"Expected",authority);
            WriteValue(state,"ClientTicket",Activator.CreateInstance(Fixes.GetNestedType("WireTicket",Any)!,Any,null,
                new object[]{run,(long)epoch,Generation,1,"fixture"},null)!);
            WriteValue(state,"ClientOpen",true);
        }
        InsertContext("WireStates",state);
    }

    static readonly string[] eventsByRoom = { "startAmazonSurvivalBossFight", "startAmazonTacticBossFight", "startAmazonBrutalBossFight" };
    static HiddenTrigger[] Zones()
    {
        var zones = Enumerable.Range(0,6).Select(i => {
            var zone = Actor<HiddenTrigger>();
            zone.cx = (i / 2 + 1) * 10;
            zone.genericEventId = NameInGame(eventsByRoom[i / 2]);
            return zone;
        }).ToArray();
        Bucket(60264,zones);
        return zones;
    }
    static void LateEntry()
    {
        Hooks.Unpatch(Method(typeof(dc.level.LevelMap),"getRoomAt"), Method(typeof(BossReplicaOwnerChecks),nameof(ReadRoom)));
        Hooks.Patch(Method(typeof(dc.level.LevelMap),"getRoomAt"),prefix:new HarmonyLib.HarmonyMethod(Method(typeof(BossReplicaOwnerChecks),nameof(ArenaAt))){priority=HarmonyLib.Priority.First});
        if (Sync.GetMethod("RepairServantRooms",Any) is { } repair)
            Hooks.Patch(repair,transpiler:new HarmonyLib.HarmonyMethod(Method(typeof(BossReplicaOwnerChecks),nameof(StubDoor))));
        Patch(typeof(NetNode),"SendBossCine",nameof(CaptureNotice));
        rooms = Enumerable.Range(0,3).Select(i=>Blank<dc.level.Room>()).ToArray();
        var mod = RuntimeHelpers.GetUninitializedObject(Mod);
        Field(Mod,"_netRole").SetValue(mod,NetRole.Client);
        for (int fight = 1; fight <= 3; fight++)
        {
            string? Result(bool finished)
            {
                BeginMode("host");
                Field(typeof(NetNode),"_role").SetValue(net, NetRole.Host);
                var (manager,actors,_) = LighthouseRoom();
                var zones = Zones();
                for(int i=0;i<fight*2;i++) zones[i].used = true;
                int cleared = finished ? fight : fight-1;
                manager.amazonSurvival.didTriggerDoor = cleared >= 1;
                manager.amazonTactic.didTriggerDoor = cleared >= 2;
                manager.openedDoors = true; // also true during some live scenes
                if (fight == 3)
                {
                    actors[0].life = actors[1].life = 0;
                    if (finished) actors[2].life = 0;
                }
                SetWorld(true,5);
                notice = null;
                Sync.GetMethod("ServantProgress",Any)?.Invoke(null,new object?[]{net,null,null});
                return notice;
            }
            var active = Result(false);
            var done = Result(true);
            foreach (bool restored in new[]{false,true})
            {
                BeginMode("existing client");
                var (manager,actors,_) = LighthouseRoom();
                var zones = Zones();
                var doors = Enumerable.Range(1,3).Select(i=>{
                    var d=Actor<BossDoor>(); d.cx=i*10+1; d.locked=d._closed=true; return d;
                }).ToArray();
                Bucket(30847,doors);
                SetWorld(false,5);
                int calls=0;
                int index = fight-1;
                var trigger = zones[2*index];
                void Enter()
                {
                    Hook_HiddenTrigger.orig_trigger orig = (z,h) => {
                        if (z.used) return;
                        calls++; z.used = true; doors[index].locked=doors[index]._closed=true;
                    };
                    Method(Mod,"TriggerStoryScene").Invoke(mod,new object[]{orig,trigger,Hero,eventsByRoom[index]});
                }
                void Deliver(string? packet)
                {
                    if (packet == null) return;
                    object?[] parsed = {packet,null,null,null,null,null,null,null,null};
                    Require((bool)Method(Mod,"TryParseBossCinePayload").Invoke(null,parsed)!, "BOSSCINE parse");
                    Method(Mod,"ReceiveHostScene").Invoke(mod,new object?[]{net,parsed[1],parsed[2]});
                }
                Enter();
                Check(calls == 0 && !trigger.used,"S1 unknown line waits "+fight);
                calls=0; trigger.used=false;
                Deliver(done?.Replace(".5.952.",".4.952."));
                Check(!trigger.used && doors[index].locked,"S1 stale floor refused "+fight);
                if (!restored)
                {
                    Deliver(active); Enter();
                    NativeOpen(doors[index],Ref<int>.Null); // a previous room's #7019 tries every door
                    Check(calls==1 && doors[index].locked && doors[index]._closed,"S1 live intro and seal "+fight);
                    calls=0; trigger.used=false;
                }
                else trigger.used=true;
                Deliver(done); Deliver(active);
                if (restored) trigger.used=false; // ReplayCutBossIntro can rearm a zone
                Enter();
                Check(calls==0 && trigger.used && zones[2*index+1].used && !doors[index].locked &&
                    !doors[index]._closed && doors.Skip(fight).All(d=>d.locked && d._closed) && onDies==0,
                    $"S1 LateEntry fight={fight} restored={restored} calls={calls} active={active!=null} done={done!=null} used={trigger.used}/{zones[2*index+1].used} doors={string.Join(",",doors.Select(d=>d.locked))} died={onDies}");
                doors[index].locked = doors[index]._closed = true; // #6951
                Deliver(done);
                Check(!doors[index].locked && !doors[index]._closed,"S1 restored lock "+fight);
            }
        }
    }

    sealed class PrepareSink : Serilog.Core.ILogEventSink
    {
        public readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent e) => Lines.Add(e.RenderMessage());
    }
    static void CheckPrepare(AmazonSurvival c, AmazonTactic a)
    {
        var instance = RuntimeHelpers.GetUninitializedObject(Sync);
        var prepare = (Hook_OldSkill.hook_prepare)Method(Sync,"Hook_OldSkill_prepare").CreateDelegate(typeof(Hook_OldSkill.hook_prepare),instance);
        var target = (Hook_OldMobSkill.hook_prepareOnOwnerTarget)Method(Sync,"Hook_OldMobSkill_prepareOnOwnerTarget")
            .CreateDelegate(typeof(Hook_OldMobSkill.hook_prepareOnOwnerTarget),instance);
        var skill = Blank<OldMobSkill>(); skill.id = NameInGame("shoot"); skill.owner=a;
        Call("MarkClientBossSkillCallbackLease",a);
        a.teleportTo = a.currentSpot = a.lastStablePt = a.curTarget = null;
        a.aTarget = a.curTargetEntity = null;
        Hero.cx=148; Hero.cy=274;
        bool charged = prepare((_,_)=>true,skill,null);
        int x=-1;
        try { if(charged) x=a.curTargetEntity.cx; } catch(NullReferenceException) { }
        Check(x==148 && a.curTarget?.cx==148 && a.teleportTo?.cx==a.cx && a.lastStablePt?.cy==a.cy &&
            a.currentSpot?.cx==a.cx,"S2 shoot skipped AI #27274 -> #27275:6 + missing points");
        chargingShot = skill;
        a.oldSkills = chargingSkills = Blank<ArrayObj>();
        chargingSkills.length=1;
        skill.chargeF=2;
        a.curTargetEntity=null;
        a.curTarget=null;
        RosterType.GetMethod("ReadyForSecondFight",Any)?.Invoke(null,new object?[]{a,null});
        Check(a.curTargetEntity?.cx==148 && a.curTarget?.cx==148,"S2 crossing intro with active charge");
        skill.chargeF=0;
        // The host walks in first: his Euterpe shoots before the guest's own scene has set the flag, and
        // the third scene clears it again. Neither may leave the charge without a target.
        foreach(bool third in new[]{false,true})
        {
            string when=third?"third fight":"late guest";
            a.inSecondBossFight=false; a.inThirdBossFight=third;
            a.curTargetEntity=null; a.curTarget=null; a.teleportTo=a.lastStablePt=null;
            bool ready=prepare((_,_)=>true,skill,null);
            Check(ready && a.curTargetEntity?.cx==148 && a.curTarget?.cx==148,"S2 shoot without the flag, "+when);
            Check(a.teleportTo==null && a.lastStablePt==null,"S2 no invented place without the flag, "+when);
            a.curTargetEntity=null; a.curTarget=null; skill.chargeF=2;
            RosterType.GetMethod("ReadyForSecondFight",Any)?.Invoke(null,new object?[]{a,null});
            Check(a.curTargetEntity?.cx==148 && a.curTarget?.cx==148,"S2 running charge without the flag, "+when);
            skill.chargeF=0;
        }
        a.inSecondBossFight=true; a.inThirdBossFight=false;
        a.teleportTo=new Point(a.cx,a.cy); a.lastStablePt=new Point(a.cx,a.cy);
        var old = a.curTarget = new Point(9,8);
        var native = a.curTargetEntity = Actor<Archer>();
        prepare((_,_)=>true,skill,null);
        Check(a.curTarget==old && a.curTargetEntity==native,"S2 keep native shooting pair");
        skill.id=NameInGame("teleportJump"); skill.owner=c; c.aTarget=null;
        Check(!prepare((_,_)=>true,skill,null),"S2 #7065 no aim");
        var previous=Serilog.Log.Logger;
        var sink=new PrepareSink();
        Serilog.Log.Logger=new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        try
        {
            int caught=0;
            foreach(var owner in new AmazonBase[]{c,a})
            {
                skill.owner=owner;
                Call("MarkClientBossSkillCallbackLease",owner);
                foreach(var name in new[]{"probe1","probe2"})
                {
                    skill.id=NameInGame(name);
                    for(int i=0;i<4;i++)
                    {
                        if(!prepare((_,_)=>throw new InvalidOperationException("windup"),skill,null)) caught++;
                        if(!target((_,_,_)=>throw new InvalidOperationException("nested"),skill,null,null)) caught++;
                    }
                }
            }
            Check(caught==32 && sink.Lines.Count==4 && sink.Lines.All(l=>l.Contains("probe") && l.Contains("Amazon")),
                $"S2 prepare refused={caught} warnings={sink.Lines.Count}");
        }
        finally { Serilog.Log.Logger=previous; }
    }

    private static void ReplayRetreats()
    {
        Fields(typeof(AmazonBase), "didIntroduce", "teleportTo");
        Fields(typeof(AmazonTactic),"curTarget","curTargetEntity","currentSpot");
        Fields(typeof(Entity),"lastStablePt");
        Fields(typeof(Mob),"aTarget","oldSkills");
        Fields(typeof(OldSkill),"owner","id","chargeF");
        Fields(typeof(HiddenTrigger),"genericEventId","used");
        Fields(typeof(Door),"locked","_closed");
        Fields(typeof(dc.pr.Game),"curCine");
        Fields(typeof(dc.libs.Process),"destroyed");
        Patch(typeof(HaxeProxyBase),"ToString",nameof(ReadName));
        Fields(typeof(AmazonSurvival), "tryToPreventDeathBool");
        Fields(typeof(AmazonTactic), "tryToPreventDeathBool");
        Fields(typeof(Entity), "cd");
        Fields(typeof(Level), "game");
        Fields(typeof(dc.pr.Game), "hero");
        Fields(typeof(Point), "cx", "cy");
        Patch(typeof(Point).GetConstructor(new[] { typeof(int), typeof(int) })!, nameof(NewPoint));
        Hooks.Unpatch(Method(typeof(ArrayObj), "getDyn"), Method(typeof(BossReplicaOwnerChecks), nameof(At)));
        Patch(typeof(ArrayObj), "getDyn", nameof(ReadAffectOrEntity));
        Patch(typeof(Entity), "getAllAffects", nameof(AffectTable));
        Patch(typeof(AttackUtils).GetProperty("Class", Any)!.GetMethod!, nameof(Attacks));
        Patch(typeof(_AttackUtils).GetProperty("createFromHero", Any)!.GetMethod!, nameof(SceneAttack));
        Patch(typeof(AmazonSurvival), "tryToPreventDeath", nameof(NativeRetreat));
        Patch(typeof(AmazonTactic), "tryToPreventDeath", nameof(NativeRetreat));
        Patch(typeof(ModCore.Utilities.StringUtils), "AsHaxeString", nameof(SpotName));
        Patch(typeof(dc.level.Room).GetMethods(Any).Single(m => m.Name == "getMarker" && m.GetParameters().Last().ParameterType.IsByRef), nameof(Spot));
        BeginMode("host");
        Field(typeof(NetNode), "_role").SetValue(net, NetRole.Host);
        affectTable = Blank<ArrayObj>();
        affectTable.length = 81;
        affectLists = Enumerable.Range(0,81).Select(_ => Blank<ArrayObj>()).ToArray();
        foreach (int i in new[]{5,27,80,76}) affectLists[i].length = 1;
        string cue = (string)Call("BuildMobAffectPresencePayload", Actor<AmazonSurvival>())!;
        Require(cue == "5.27.76.80", "#7081/#7266 effect table encoded");
        foreach (int first in new[] {1,2})
        {
            BeginMode("existing client");
            var (owner, local, rows) = LighthouseRoom(12,85);
            level.game = Blank<dc.pr.Game>();
            level.game.hero = Hero;
            rows = rows.Select(r => r with { BossOwner = -1 }).ToArray();
            RegistryBatch(rows);
            Later();
            Require(rows.Select((r,i) => ReferenceEquals(local[i],ById(r.NetId))).All(x => x), "C3 admitted original slots");
            down.Clear(); scene.Clear(); Array.Fill(locks, true);
            retreats = 0;
            foreach (var a in local) { a.cd = Blank<dc.tool.Cooldown>(); a.life = 100; }
            var c = (AmazonSurvival)local[1];
            c.didIntroduce = c.inFirstBossFight = true;
            int stamp = 100;
            void State(int i, int hp, string effects)
            {
                var r = rows[i];
                Call("ApplyIncomingHostMobStates", (object)new[] {
                    new NetNode.MobStateSnapshot(r.NetId, 96,144,1,hp,100,"",r.Type,effects,Generation,++stamp) });
            }
            void Finish(int count)
            {
                Check(retreats == count && locks.All(b => b) && !owner.openedDoors && scene.Count >= 2 &&
                    onDies == 0, $"C3 order={first} queued={scene.Count} callbacks={retreats} before doors");
                if (scene.Count == 0) return;
                scene.Dequeue()();
                Check(locks.All(b => b), "C3 drink precedes doors");
                while (scene.Count > 0) scene.Dequeue()();
                Check(locks.All(b => !b) && owner.openedDoors && c.didTriggerDoor && onDies == 0,
                    $"C3 native #7019 open 5 before death after {count}");
            }
            arena = false; State(1,1,cue); arena = true;
            State(1,1,"5.27.80"); State(1,2,cue); Snap(6811, rows[1].Type, 1);
            Check(retreats == 0 && locks.All(b => b), "C3 chase, partial, >1 HP, missing metadata");
            level.game.curCine=Blank<dc.GameCinematic>();
            c.didIntroduce=false;
            State(1,1,cue); State(1,100,"-");
            Check(retreats==0,"S1 first surrender during intro waits");
            c.didIntroduce=true;
            level.game.curCine=null;
            Sync.GetMethod("RetryServantRetreats",Any)?.Invoke(null,new object[]{net});
            Check(retreats==1,"S1 IntroCovered first after HP restoration");
            State(1,1,cue); State(1,1,cue);
            Finish(1);
            // QA advanced the guest to the second scene even when the first retreat did not run.
            State(1,100,"-");
            Array.Fill(locks,true); owner.openedDoors = false;
            foreach (var a in local.Skip(1))
            { a.didTriggerDoor = false; a.inSecondBossFight = a.didIntroduce = true; }
            // #15928 after #15923. A charge callback must have a point
            // even if the earlier charge-start that allocates it was skipped.
            c.teleportTo = null;
            var tick = Method(RosterType,"FixedUpdateCalliope").CreateDelegate<Hook_AmazonSurvival.hook_fixedUpdate>();
            tick(a => Check(a.teleportTo != null && a.teleportTo.cx == a.cx && a.teleportTo.cy == a.cy,
                "C3 second intro jump target present before fixedUpdate"), c);
            var target = c.teleportTo = new Point(4,5);
            tick(a => Check(a.teleportTo == target, "C3 retain native teleport target"), c);
            CheckPrepare(c,(AmazonTactic)local[2]);
            if (retreats == 0) continue;
            hasSpot = false;
            State(first,1,cue);
            Check(retreats == 1, "C3 no behindDoor marker, no native call");
            hasSpot = true;
            level.game.curCine=Blank<dc.GameCinematic>();
            State(first,1,cue); State(first,100,"-");
            Check(retreats==1,"S1 second intro blocks KO");
            level.game.curCine=null;
            Sync.GetMethod("RetryServantRetreats",Any)?.Invoke(null,new object[]{net});
            Check(retreats==2 && down.Contains(local[first]),"S1 IntroCovered second sister="+first);
            State(first,1,cue); State(first,1,cue);
            Check(down.Contains(local[first]) && scene.Count == 0 && retreats == 2 && locks.All(b => b),
                $"C3 order={first} first KO alone stays locked");
            State(3-first,1,cue); State(3-first,1,cue);
            Finish(3);
            Check(local[2].didTriggerDoor, "C3 both sisters end room two");
            Array.Fill(locks,true); owner.openedDoors = false;
            foreach (var a in local) a.inThirdBossFight = a.didIntroduce = true;
            foreach (int i in new[]{0,1,2}) State(i,1,cue);
            Check(retreats == 3 && onDies == 0, "C3 third retreat forbidden");
            foreach (var row in rows)
            {
                Die(row.NetId,row.Type); Die(row.NetId,row.Type); Later();
                if (local.All(a => a.life <= 0 || a.destroyed)) Array.Fill(locks,false); // #7145/#7163
                Check(locks.All(b => b == (onDies < 3)), $"C3 exit after three, deaths={onDies}");
            }
            Check(onDies == 3 && !locks.Any(b => b), "C3 three terminals, exit eligible");
        }
        LateEntry();
        foreach(var (fight,stale) in new[]{(1,false),(2,false),(2,true)})
        {
            // stale: the guest lay on the ground when fight one ended, so nothing cleared Calliope's first flag.
            int who=stale?1:fight;
            BeginMode("existing client");
            var (owner,local,rows)=LighthouseRoom(12,85);
            level.game=Blank<dc.pr.Game>(); level.game.hero=Hero;
            rows=rows.Select(r=>r with {BossOwner=-1}).ToArray();
            RegistryBatch(rows); Later(); Zones();
            int cell=10*fight+1;
            Hero.cx=1; arena=false; retreats=0; down.Clear(); scene.Clear(); Array.Fill(locks,true);
            foreach(var a in local)
            {
                a.cx=cell; a.cd=Blank<dc.tool.Cooldown>(); a.life=100;
                a.inFirstBossFight=a.inSecondBossFight=a.didIntroduce=false;
            }
            int stamp=100;
            void Row(int hp,string payload)
            {
                var r=rows[who];
                Call("ApplyIncomingHostMobStates",(object)new[]{
                    new NetNode.MobStateSnapshot(r.NetId,cell*24+12,144,1,hp,100,"",r.Type,payload,Generation,++stamp)});
            }
            Row(1,cue); Row(100,"-");
            Call("FlushClientBirthWork",net);
            Check(retreats==0,"S1 outside no phase "+fight);
            foreach(var a in local.Skip(1))
            {
                a.didIntroduce=true;
                a.inFirstBossFight=fight==1 || stale && a is AmazonSurvival;
                a.inSecondBossFight=fight==2;
            }
            arena=true; Hero.cx=cell;
            for(int i=0;i<4;i++) Call("FlushClientBirthWork",net);
            Check(retreats==1 && (fight==1 ? scene.Count>=2 : down.Contains(local[who]) && locks.All(b=>b)),
                $"S1 OutsideCovered room={fight} stale={stale} callbacks={retreats}");
            if(stale) Check(!local[1].inFirstBossFight,"S1 the missed end of fight one is made up");
        }
    }
}
