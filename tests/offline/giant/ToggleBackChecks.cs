using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;

public static partial class BossReplicaOwnerChecks
{
    static void SetMenu(bool enabled)
    {
        if (PhysicalSetting != enabled) Require(MenuSwitch() == enabled, "menu failed");
    }

    // This menu option leaves mob sync active. ToggleMobsSyncSetting itself
    // clears tracking, so the archived off/on teardown is checked separately.
    static void ToggleWavePosition()
    {
        var menu = Sync.Assembly.GetTypes().Single(t => t.Name == "SettingsUI");
        var toggle = Method(menu, "ToggleVerticalSyncSetting").CreateDelegate<Func<bool>>();
        bool changed = toggle();
        RunFrames(3);
        Require(toggle() != changed && PhysicalSetting, "vertical position menu round trip failed");
    }

    static int RetainedHostParts(NetNode.MobRegistryEntry[] rows, BeholderTtcl[] originals, Beholder owner)
    {
        bool Once(dc.hl.types.ArrayObj list, BeholderTtcl part) =>
            Arrays[list].Take(list.length).Count(m => ReferenceEquals(m, part)) == 1;
        return rows.Where((row, i) => ById(row.NetId) is BeholderTtcl part &&
            ReferenceEquals(part, originals[i]) && ReferenceEquals(part.bldr, owner) &&
            part.initDone && !part.destroyed && Once(level.entities, part) &&
            Once(Buckets[TentacleClass], part) && Once(Buckets[32068], part) && Once(Buckets[38538], part)).Count();
    }

    static Mob MakeReceiptRoom(System.Type type)
    {
        if (type != typeof(DookuBeast)) {
            var mob = ReviewNativeBody(type);
            level.entities.push(mob);
            return mob;
        }
        var manager = Actor<DookuManager>();
        Bucket(DraculaClass, manager);
        var beast = (DookuBeast)CinematicFactory(type, manager, 27, 25);
        level.boss = manager.dookuBeast = beast;
        level.entities.push(beast);
        return beast;
    }

    public static void ToggleReceipts()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        WireTrafficHooks();
        int id = 8200;
        foreach (var (type, marker) in Earned) {
            var packet = HostStory(type, ++id, marker);
            foreach (bool initiallyOn in new[] { false, true })
            foreach (bool toggleBeforeConsume in new[] { false, true }) {
                SetMenu(true);
                BeginMode("existing client");
                PhysicalHandshake();
                SetMenu(initiallyOn);
                var body = MakeReceiptRoom(type);
                string run = Guid.NewGuid().ToString("N");
                PhysicalReceive(packet.Live, run);
                string wire = EncodeHostDeath(id, packet.Row.Type, marker);
                long accepted = (long)Field(Fixes, "WireAccepted").GetValue(null)!;
                IngestDeath(wire);
                IngestDeath(wire);
                Require(PendingDeaths() > 0, "valid live death never entered the queue");
                if (!toggleBeforeConsume) GameFrame();
                SetMenu(!initiallyOn);
                GameFrame();
                SetMenu(initiallyOn);
                IngestDeath(wire); // Menu reset closed this ticket.
                RunFrames(60);
                int immediate = grants.Count(x => x == marker);
                int local = body.life;
                long good = (long)Field(Fixes, "WireAccepted").GetValue(null)! - accepted;
                PhysicalReceive(packet.Dead, run);
                Console.WriteLine($"TOGGLE-RECEIPT marker={marker} initial={initiallyOn} menuBeforeFrame={toggleBeforeConsume} accepted={good} beforeSnapshot={immediate} afterSnapshot={grants.Count(x => x == marker)} hpBeforeSnapshot={local} queued={PendingDeaths()}");
                Require(good == 2 && immediate == 1 && grants.Count(x => x == marker) == 1 && PendingDeaths() == 0,
                        "an accepted reward must survive both menu resets and duplicate receipts");
                if (!initiallyOn || toggleBeforeConsume)
                    Require(local > 0, "reward-only consumption killed a local boss");
            }
        }
    }

    public static void ToggleReveal()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        var host = HostStory(typeof(Dooku), 8310);
        foreach (bool revealFirst in new[] { true, false })
        foreach (bool bindFirst in new[] { true, false }) {
            SetMenu(true);
            BeginMode("existing client");
            PhysicalHandshake();
            var manager = Actor<DookuManager>();
            Bucket(DraculaClass, manager);
            var intro = Blank<dc.cine.EnterDookuBossRoom>();
            intro.boss = (Dooku)CinematicFactory(typeof(Dooku), manager, 27, 25);
            var boss = intro.boss;
            level.boss = boss;
            level.entities.push(boss);
            string run = Guid.NewGuid().ToString("N");
            if (bindFirst) PhysicalReceive(host.Live, run);
            if (revealFirst) DrawSlice(10836, 2, 11, intro);
            SetMenu(false);
            if (!revealFirst) DrawSlice(10836, 2, 11, intro);
            RunFrames(60);
            bool off = boss.visible && boss.spr.visible;
            SetMenu(true);
            RunFrames(60);
            SetMenu(false);
            RunFrames(60);
            bool survived = ReferenceEquals(boss, intro.boss) && !boss.destroyed && boss.life > 0;
            Console.WriteLine($"TOGGLE-REVEAL revealFirst={revealFirst} bindFirst={bindFirst} off={off} finalBody={boss.visible} finalSprite={boss.spr.visible} sameLiveScene={survived}");
            Require(off && boss.visible && boss.spr.visible && survived, "menu round trip lost the native reveal");
        }
    }

    public static void ToggleAward()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        AwardHooks();
        var host = HostStory(typeof(DookuBeast), 8320, 'V');
        foreach (bool wireFirst in new[] { true, false })
        foreach (bool qualified in new[] { true, false }) {
            SetMenu(true);
            BeginMode("existing client");
            PhysicalHandshake();
            SetMenu(false);
            reviewAwardList = NativeList();
            reviewAwardValues = new object?[8];
            level.game = ReviewGame;
            ReviewGame.endGameAchievements = reviewAwardList;
            var beast = (DookuBeast)MakeReceiptRoom(typeof(DookuBeast));
            string run = Guid.NewGuid().ToString("N");
            var attack = Blank<AttackData>();
            if (qualified) attack.sourceWeapon = Blank<dc.tool.weap.VampireKiller>();
            void Local() => Call("RecordWeaponFinish", beast, attack, (Func<bool>)(() => PinnedWeaponFinish(beast, attack)));
            if (wireFirst) PhysicalReceive(host.Dead, run); else Local();
            SetMenu(true);
            GameFrame();
            SetMenu(false);
            GameFrame();
            if (wireFirst) Local(); else PhysicalReceive(host.Dead, run);
            int stored = reviewAwardValues.Count(x => x is dc.achievements.EAchievement.FEAT_VKILLER_KILL_DOOKU);
            Console.WriteLine($"TOGGLE-AWARD wireFirst={wireFirst} qualified={qualified} stored={stored} length={reviewAwardList.length} sameList={ReferenceEquals(reviewAwardList, ReviewGame.endGameAchievements)}");
            Require(stored == 1 && reviewAwardList.length == 1 && ReferenceEquals(reviewAwardList, ReviewGame.endGameAchievements),
                    "wrong stored native award after menu round trip");
        }
    }

    public static void ToggleSeal()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        WireTrafficHooks();
        supplyDetachedLogger = true;
        CompleteDetachedLogger();
        Fields(typeof(dc.en.inter.Door), "locked", "_closed");
        PatchBody(typeof(TimeKeeper));
        var death = Method(typeof(TimeKeeper), "onDie");
        Hooks.Unpatch(death, Method(typeof(BossReplicaOwnerChecks), nameof(ReviewDeath)));
        Patch(death, nameof(DeathAndNativeUnlock));
        var packet = HostStory(typeof(TimeKeeper), 8330);
        frame++;
        string nextDead = Snapshot();
        Require(nextDead != packet.Dead, "host did not capture the next snapshot frame");
        foreach (bool lockFirst in new[] { true, false })
        foreach (bool witnessed in new[] { true, false }) {
            SetMenu(true);
            BeginMode("existing client");
            PhysicalHandshake();
            string run = Guid.NewGuid().ToString("N");
            var body = ReviewRebuiltBody(typeof(TimeKeeper));
            reviewDoor = NewLockedReviewDoor();
            PhysicalReceive(packet.Live, run);
            if (witnessed) {
                IngestDeath(EncodeHostDeath(packet.Row.NetId, packet.Row.Type, '\0'));
                GameFrame();
                Require(body.life == 0 && onDies == 1, "original death was not witnessed on the wire");
                RecreateClientRoom(false, false);
                body = ReviewRebuiltBody(typeof(TimeKeeper));
                reviewDoor = NewLockedReviewDoor();
            }
            if (lockFirst) DrawSlice(8872, 62, 63, reviewDoor);
            PhysicalReceive(packet.Dead, run);
            if (!lockFirst) DrawSlice(8872, 62, 63, reviewDoor);
            // Give the intro another opportunity to seal while the local fight
            // owns this room. No more host death or roster messages follow.
            SetMenu(false);
            DrawSlice(8872, 62, 63, reviewDoor);
            RunFrames(3);
            bool localSeal = reviewDoor.locked;
            SetMenu(true);
            // A real menu reset requests a new ticket. Capture the host's next
            // full snapshot of the same (already completed) boss.
            PhysicalReceive(nextDead, run);
            DrawSlice(8872, 62, 63, reviewDoor);
            RunFrames(180);
            bool locked = reviewDoor.locked;
            Console.WriteLine($"TOGGLE-SEAL lockFirst={lockFirst} witnessed={witnessed} localSeal={localSeal} after180={locked} hp={body.life} callbacks={onDies}");
            Require(localSeal && !locked && body.life == 0 && onDies == 1, "late seal after option round trip");
        }
    }

    public static bool PinnedConciergeDeath(Mob __instance)
    {
        DeathHook(m => { onDies++; m.life = 0; m.onDieDone = true; }, __instance);
        // #11628 calls the entire isLast loop (#11625) before its door operation.
        if ((bool)NativeOps(11625, 0, 54, __instance)!) DrawSlice(8873, 7, 8, reviewDoor);
        return false;
    }

    static Behemoth[] CreateConcierges()
    {
        OrderRoom();
        Behemoth Spawn(int x)
        {
            var boss = Blank<Behemoth>();
            boss.__uid = ++nextFixtureUid;
            NativeOps(859, 0, 2, boss, x, 6);
            NativeOps(790, 0, 16, boss, level);
            itemKind = Kind(typeof(Behemoth));
            boss.type = ItemName;
            boss.life = boss.maxLife = 100;
            boss.initDone = boss.visible = boss.isOnScreen = true;
            boss.spr = Blank<dc.libs.heaps.slib.HSprite>();
            boss.spr.visible = true;
            return boss;
        }
        var first = Spawn(4);
        level.boss = first;
        var pair = new[] { first, Spawn(5) };
        Bucket(13045, pair);
        return pair;
    }

    public static void ToggleConcierges()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        WireTrafficHooks();
        supplyDetachedLogger = true;
        CompleteDetachedLogger();
        Fields(typeof(dc.en.inter.Door), "locked", "_closed");
        Fields(typeof(Level), "entitiesGC", "savedEntities");
        PatchBody(typeof(Behemoth));
        var death = Method(typeof(Behemoth), "onDie");
        Hooks.Unpatch(death, Method(typeof(BossReplicaOwnerChecks), nameof(ReviewDeath)));
        Patch(death, nameof(PinnedConciergeDeath));
        Hooks.Patch(Method(Sync, "TryGetMobSyncId"), postfix: new HarmonyMethod(Method(Fixes, "ObserveRuntimeBirth")));
        Hooks.Patch(Method(Sync, "RememberHostDeathTombstoneLocked"), postfix: new HarmonyMethod(Method(Fixes, "ObserveRecordedDeath")));
        Patch(typeof(NetNode), "HasAnyConnection", nameof(Skip));
        foreach (bool primaryFirst in new[] { true, false }) {
            SetMenu(true);
            BeginMode("existing client");
            Role("host");
            PhysicalLevel();
            Set("nextRuntimeSyncId", 8700);
            var doc = NewJoinType("MobManifest");
            WriteValue(doc, "Generation", Generation);
            WriteValue(doc, "Epoch", 1L);
            WriteValue(doc, "Level", "offline-story");
            AttachStore(doc);
            var host = CreateConcierges();
            Require(Call("RebuildMobArray", level) is true, "host room did not rebuild");
            foreach (var m in host) {
                object?[] id = {m, -1};
                Require(Call("TryGetMobSyncId", id) is true, "host never allocated its native boss");
            }
            var rows = HostRegistry().OrderBy(r => r.Spawn.X).ToArray();
            Require(rows.Length == 2 && rows[0].Spawn.X == 4 && rows[1].Spawn.X == 5, "distinct registered cells missing");
            string live = Snapshot();
            int first = primaryFirst ? 0 : 1, other = 1 - first;
            reviewDoor = NewLockedReviewDoor();
            host[first].onDie();
            string half = Snapshot();
            host[other].onDie();
            string dead = Snapshot();

            foreach (bool toggleBetween in new[] { false, true }) {
                BeginMode("existing client");
                PhysicalHandshake();
                var pair = CreateConcierges();
                reviewDoor = NewLockedReviewDoor();
                string run = Guid.NewGuid().ToString("N");
                PhysicalReceive(live, run);
                Require(pair.Select((m,i) => ReferenceEquals(m, ById(rows[i].NetId))).All(v => v), "wrong physical boss");
                void Send(int index) {
                    IngestDeath(EncodeHostDeath(rows[index].NetId, rows[index].Type, '\0'));
                    GameFrame();
                }
                Send(first);
                Console.WriteLine($"CONCIERGE-FIRST primaryFirst={primaryFirst} ids={rows[0].NetId},{rows[1].NetId} hp={pair[0].life},{pair[1].life} locked={reviewDoor.locked} callbacks={onDies} queued={PendingDeaths()}");
                Require(reviewDoor.locked && pair[first].life == 0 && pair[other].life > 0, "door released its living sibling");
                if (toggleBetween) {
                    SetMenu(false); GameFrame(); SetMenu(true);
                    PhysicalReceive(half, run);
                    Require(reviewDoor.locked && pair[other].life > 0, "menu ignored surviving sibling");
                }
                Send(other);
                Require(onDies == 2 && !reviewDoor.locked, "final original death did not release its door");
                RecreateClientRoom(false, false);
                pair = CreateConcierges();
                reviewDoor = NewLockedReviewDoor();
                if (!toggleBetween) { SetMenu(false); GameFrame(); SetMenu(true); }
                PhysicalReceive(dead, run);
                RunFrames(180);
                Console.WriteLine($"TOGGLE-CONCIERGE primaryFirst={primaryFirst} toggleBetween={toggleBetween} hp={pair[0].life},{pair[1].life} locked={reviewDoor.locked} callbacks={onDies}");
                Require(pair.All(m => m.life == 0) && !reviewDoor.locked && onDies == 2, "completed pair failed to release rebuilt exit");
            }
        }
    }

    public static void ToggleWaveGc()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        supplyDetachedLogger = true;
        CompleteDetachedLogger();
        WireTrafficHooks();
        Fields(typeof(Level), "entitiesGC", "savedEntities");
        Fields(typeof(Entity), "isAlwaysUpdated", "isFreeze");
        Fields(typeof(Mob), "aTarget");
        Fields(typeof(OldSkill), "owner");
        var destroy = Method(typeof(BeholderTtcl), "destroy");
        destroy = Method(destroy.DeclaringType!, "destroy");
        Hooks.Unpatch(destroy, Method(typeof(BossReplicaOwnerChecks), nameof(Destroy)));
        Patch(destroy, nameof(QueueOrderDestroy));
        // Install the registered constructor/factory and native destroy endpoints for both peers.
        var factory = Method(typeof(Beholder), "createTentacles");
        Hooks.Unpatch(factory, Method(typeof(BossReplicaOwnerChecks), nameof(NativeWave)));
        Patch(factory, nameof(RegisteredWaveEntry));
        var execute = Method(Sync, "Hook_OldSkill_execute").CreateDelegate<Action<Hook_OldSkill.orig_execute,OldSkill,double?>>(mobFrames);
        foreach (int width in new[] { 0, 3, 4 }) {
            var rows = Array.Empty<NetNode.MobRegistryEntry>();
            string manifest;
            if (width == 0) manifest = HostStory(typeof(Beholder), DefaultBossId).Live;
            else {
                rows = HostGroup(Enumerable.Repeat(Tt, width).ToArray(), 8450, false, withBody:true).Rows;
                var hostBoss = ById(DefaultBossId)!;
                Origin(hostBoss);
                var doc = NewJoinType("MobManifest");
                WriteValue(doc, "Generation", Generation);
                WriteValue(doc, "Epoch", 1L);
                WriteValue(doc, "Level", "offline-story");
                AttachStore(doc);
                Fix("CaptureBirth", doc, hostBoss, DefaultBossId, false, null);
                foreach (var row in rows) Fix("CaptureBirth", doc, ById(row.NetId), row.NetId, false, null);
                manifest = Snapshot();
            }
            foreach (int localWidth in new[] { 3, 4 }) {
                SetMenu(true);
                BeginMode("existing client");
                PhysicalHandshake();
                OrderRoom();
                var boss = (Beholder)ReviewNativeBody(typeof(Beholder));
                level.entities.push(boss);
                Bucket(TentacleClass);
                SetMenu(false);
                var skill = Blank<OldMobSkill>();
                skill.owner = boss;
                execute((_, _) => boss.createTentacles(localWidth, localWidth > 3), skill, 1);
                var local = WaveActors.Where(x => ReferenceEquals(x.Owner, boss)).Select(x => x.Part).ToArray();
                Require(local.Length == localWidth && local.All(InUpdateList), "off fight lost its native wave");
                SetMenu(true);
                SetMenu(false);
                for (int i = 0; i < 10; i++) { frame++; GameFrame(); AdvanceNative(); }
                Require(local.All(m => dispatches.GetValueOrDefault(m) > 0 && !m.destroyed), "off-again wave stopped running");
                SetMenu(true);
                int start = disposed;
                PhysicalReceive(manifest, Guid.NewGuid().ToString("N"));
                Require(ReferenceEquals(boss, ById(DefaultBossId)), "host row did not bind the level boss");
                var sibling = OrderArcher(10);
                NativeOps(861, 0, 15, sibling);
                foreach (var row in rows) IngestDeath(EncodeHostDeath(row.NetId, row.Type, '\0'));
                int before = local.Sum(m => dispatches.GetValueOrDefault(m));
                for (int i = 0; i < 180; i++) { frame++; GameFrame(); AdvanceNative(); }
                bool cleared = local.All(m => m.destroyed && !InUpdateList(m) &&
                    !Arrays[level.savedEntities].Take(level.savedEntities.length).Contains(m) &&
                    !Arrays[Buckets[TentacleClass]].Take(Buckets[TentacleClass].length).Contains(m));
                int updates = local.Sum(m => dispatches.GetValueOrDefault(m)) - before;
                Console.WriteLine($"TOGGLE-WAVE local={localWidth} host={width} removedFromUpdatesAndSaves={cleared} extraDispatches={updates} nativeDisposed={disposed-start} siblingGC={!InUpdateList(sibling)} callbacks={onDies}");
                Require(cleared && updates == 0 && disposed >= start + localWidth + 1 && !InUpdateList(sibling) && onDies == width,
                        "unpublished local wave survived a full authority transfer");
            }
        }
    }
}
