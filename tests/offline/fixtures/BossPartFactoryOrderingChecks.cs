using System;
using System.Linq;
using System.Linq.Expressions;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.cine;
using dc.en;
using dc.en.mob;
using dc.hl.types;
using dc.pr;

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
        actor.visible = true;

        void NativeBase(AmazonBase sister)
        {
            // AmazonBase.init calls Mob.init then registers the initialized sister with the manager.
            Init(sister);
            FinishNativeGraphics(sister);
            sister.manager = manager;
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

    private static (AmazonManager Manager, AmazonBase[] Local, NetNode.MobRegistryEntry[] Rows) LighthouseRoom()
    {
        var manager = Actor<AmazonManager>();
        Bucket(LighthouseClass, manager);
        var local = Sisters.Select((kind, i) => InlineServantFactory(kind, SisterClasses[i], manager)).ToArray();
        Bucket(91919, local);
        level.entities = Buckets[91919];
        Require(Call("RebuildMobArray", level) is true, "admit all three scene actors");
        var rows = Sisters.Select((kind, i) => HostEntry(6810 + i, kind, Sig(kind)) with { Activation = new(27,25,true) }).ToArray();
        return (manager, local, rows);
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
        // The constructor registers before AmazonBase.init finds the manager. The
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
        Console.WriteLine($"BOSS FACTORY ORDERING {(failed == 0 ? "PASS" : "FAIL")} {passed}/{passed + failed}");
        if (failed != 0) throw new Exception($"{failed} boss factory or idle allocation checks failed");
    }
}
