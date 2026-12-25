// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.gardener;
using dc.pr;
using dc.pr.infection;
using dc.tool.atk;
using dc.tool.atk.atkSources;
using dc.tool.bossRush;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Modules;
using TwinCells.Difficulty;
using TwinCells.Platform;
using static TwinCells.Tests.Offline.TestContext;

namespace TwinCells.Tests.Offline;

public static class DifficultyRuntimeTests
{
    private static readonly Level Level = new();
    private static readonly dc.String ZombieId = new("Zombie");
    private static readonly dc.String BossId = new("Behemoth");
    private static readonly Hero Local = new(), Partner = new();
    private static readonly MobAttackSource Source = new();
    private static readonly AttackData Data = new();

    internal static NetNode Host(CoopDifficulty difficulty)
    {
        CoopDifficultyHooks.EndRun("fixture");
        MultiplayerSettingsStorage.EnableMobsSync = true;
        MultiplayerSettingsStorage.CoopDifficultyPreference = difficulty;
        ModuleHost.ActiveSwitches = new();
        var net = new NetNode { IsHost = true };
        LobbySession.NetRef = net;
        Game.Class.ME = new() { hero = Local, curLevel = Level };
        Level.entities.Clear();
        Level.savedEntities.Clear();
        Level.__uid = 25;
        CoopDifficultyHooks.BeginHostRun(net, difficulty, 0, "new");
        return net;
    }

    internal static T Enemy<T>() where T : Mob, new() =>
        new() { _level = Level, _team = Level.teamMob, type = typeof(Boss).IsAssignableFrom(typeof(T)) ? BossId : ZombieId };

    internal static TestManager Manager(int index) => HashlinkHooks.Instance.Manager(index);

    private static void InitLife(Mob mob, double life, int? maximum = null) =>
        Manager(977).Route<Action<object, double, object?>>()(mob, life, maximum);

    private static void Init(Mob mob) => Manager(978).Route<Action<object>>()(mob);

    private static void Spawn(Mob mob, int maximum)
    {
        InitLife(mob, maximum);
        Init(mob);
        CoopDifficultyHooks.ScaleHealth(mob);
        CoopDifficultyHooks.ScaleHealth(mob);
    }

    private static void Hp(Entity entity, int maximum, int life)
    {
        Equal(maximum, entity.maxLife, entity.GetType().Name + " maximum");
        Equal(life, entity.life, entity.GetType().Name + " current HP");
    }

    public static void TestServantBossIdentity(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var servant = Enemy<AmazonBase>();
        foreach (bool arena in new[] { false, true, false })
        {
            servant.Arena = arena;
            Equal(arena, DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossMob(servant), "Servant arena boss");
            Equal(arena, DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossEncounterCombatant(servant), "Servant arena combatant");
        }
    }

    // NET13 STORYA C30. One Servant carries one health pool from the tower chase into her fight, and the chase life cap
    // is a share of the maximum (f@7035). Outside Boss Rush nothing sets her health again when the fight starts.
    public static void TestServantKeepsBossHealth(TestContext test)
    {
        foreach (var (difficulty, expected) in new[] { (CoopDifficulty.Normal, 200), (CoopDifficulty.Hard, 300) })
        {
            Host(difficulty);
            var chase = Enemy<AmazonBase>();
            Spawn(chase, 100);
            Hp(chase, expected, expected);
            chase.life = chase.oldLife = expected / 2;
            chase.Arena = true;
            CoopDifficultyHooks.ScaleHealth(chase);
            Hp(chase, expected, expected / 2);
            var arena = Enemy<AmazonBase>();
            arena.Arena = true;
            Spawn(arena, 100);
            Hp(arena, expected, expected);
            // An ordinary enemy with the same native type ID keeps the ordinary factor.
            var zombie = Enemy<Mob>();
            Spawn(zombie, 100);
            Hp(zombie, 150, 150);
        }
        test.Note("the first answer outside the arena was kept for the whole run");
    }

    // The Giant's own health never drops. His fight ends with the Eye's (Eye.tryToPreventDeath
    // f@7880), which is also what the boss bar shows. A hand never dies: at zero it falls and gets up again (f@7764, f@7866).
    public static void TestGiantEyeHasBossHealth(TestContext test)
    {
        foreach (var (difficulty, expected) in new[] { (CoopDifficulty.Normal, 200), (CoopDifficulty.Hard, 300) })
        {
            Host(difficulty);
            var eye = Enemy<dc.en.mob.boss.giant.Eye>();
            Spawn(eye, 100);
            Hp(eye, expected, expected);
            var hand = Enemy<dc.en.mob.boss.giant.Hand>();
            Spawn(hand, 100);
            Hp(hand, 150, 150);
        }
        test.Note("the Eye had the ordinary factor, 150 on both");
    }

    public static void TestScreamerEliteCharge(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var mob = Enemy<Screamer>();
        Spawn(mob, 100);
        mob.life = mob.oldLife = 75;
        var hook = HookHub.Handler<Hook_Screamer.hook_initSkills>(typeof(Hook_Screamer), nameof(Hook_Screamer.initSkills));
        hook(self => self.Scream = new()
        {
            // f@28710 ops 1, 8–13. Reads its own maximum after the native elite setup.
            dynOnChargeComplete = () => InitLife(self, self.maxLife * (self.life / (double)self.maxLife), self.maxLife),
        }, mob);
        mob.Scream!.dynOnChargeComplete!();
        Hp(mob, 150, 75);
        test.Note("The native run observed 225/113");
    }

    public static void TestConciergeBossRushAndConstructor(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var concierge = Enemy<Behemoth>();
        Spawn(concierge, 100);
        var hook = HookHub.Handler<Hook_BossRushMode.hook_registerBoss>(typeof(Hook_BossRushMode), nameof(Hook_BossRushMode.registerBoss));
        var view = new virtual_applyBossRushModifier_isAlive_type_(concierge);
        hook((_, _) =>
        {
            // f@5089 calls f@11644. Modifier 1 and native 0.8 from the review replay.
            int vanilla = (int)(0.8 * concierge.maxLife);
            InitLife(concierge, vanilla, vanilla);
        }, new BossRushMode(), view);
        Hp(concierge, 160, 160);

        var bossCellsConcierge = Enemy<Behemoth>();
        InitLife(bossCellsConcierge, 100);
        int constructorMax = (int)(0.8 * bossCellsConcierge.maxLife);
        InitLife(bossCellsConcierge, constructorMax, constructorMax);
        Hp(bossCellsConcierge, 80, 80);
        Init(bossCellsConcierge);
        Hp(bossCellsConcierge, 160, 160);
        test.Note("The native run observed 320 maximum");
    }

    public static void TestVacuumUpgrade(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var mob = Enemy<U28_VacuumCleaner>();
        Spawn(mob, 100);
        mob.life = mob.oldLife = 75;
        var hook = HookHub.Handler<Hook_U28_VacuumCleaner.hook_upgrade>(typeof(Hook_U28_VacuumCleaner), nameof(Hook_U28_VacuumCleaner.upgrade));
        hook((self, amount, _, _, _) =>
        {
            // f@19337 ops 113–141. The fixture fixes the vanilla upgrade to 20 HP.
            self.life += amount;
            InitLife(self, self.life, self.maxLife + amount);
        }, mob, 20, new Ref<int>(), new Ref<double>(), new Ref<bool>());
        Hp(mob, 180, 105);
        test.Note("The native run observed 255 maximum");
    }

    private static void Sync(bool enabled)
    {
        MultiplayerSettingsStorage.EnableMobsSync = enabled;
        CoopDifficultyHooks.HostMobSyncChanged(enabled);
    }

    public static void TestLoadedMobSwitch(TestContext test)
    {
        var host = Host(CoopDifficulty.Hard);
        var boss = Enemy<GardenerBoss>();
        var mob = Enemy<Mob>();
        var retained = new Level { __uid = 26 };
        Game.Class.ME!.Retained.AddRange([Level, retained]);
        boss._level = retained;
        boss._team = retained.teamMob;
        retained.entities.Add(boss);
        Level.entities.Add(mob);
        Spawn(boss, 100);
        Spawn(mob, 100);
        mob.life = 120;
        mob.oldLife = 105;
        boss.life = 1;
        boss.oldLife = 210;
        mob.lifeBar = new();
        Sync(false);
        Hp(mob, 100, 80);
        Equal(70, mob.oldLife, "keep distinct previous HP");
        Equal(100, mob.lifeBar.Max, "bar disabled");
        Hp(boss, 100, 1);
        True(!host.PublishedMobSync, "host disabled");
        var late = Enemy<Mob>();
        Spawn(late, 100);
        Level.entities.Add(late);
        Sync(true);
        Sync(true);
        Hp(mob, 150, 120);
        Equal(105, mob.oldLife, "old HP enabled");
        Equal(150, mob.lifeBar.Max, "bar enabled");
        Hp(late, 150, 150);
        Hp(boss, 300, 3);
        Equal(210, boss.oldLife, "retained boss previous");
        True(host.PublishedMobSync, "host enabled");
        Game.Class.ME.curLevel = retained;
        CoopDifficultyHooks.ScaleHealth(boss);
        Hp(boss, 300, 3);
        test.Note("P14 Hard host ON/OFF/ON, retained boss, late spawn and repeated registration");
    }

    private sealed record Image(int Uid, int Max, int Life, int Previous, Dictionary<string,int> Flags);

    private static Image Save(Mob mob, bool fail = false, Mob? extra = null)
    {
        var game = Game.Class.ME!;
        var flags = game.data.gameFlags;
        flags.set("FlawlessBiome", 1);
        Level.savedEntities.Clear();
        Level.savedEntities.Add(mob);
        if (extra != null) Level.savedEntities.Add(extra);
        Image? image = null;
        void Native(Game g, dc.hxbit.Serializer _)
        {
            if (fail) throw new IOException("test save failure");
            image = new(mob.__uid, mob.maxLife, mob.life, mob.oldLife, new(g.data.gameFlags.Entries));
        }
        var hook = HookHub.Optional<Hook_Game.hook_serialize>(typeof(Hook_Game), nameof(Hook_Game.serialize));
        try
        {
            if (hook == null) Native(game, new());
            else hook(Native, game, new());
        }
        finally
        {
            True(ReferenceEquals(flags, game.data.gameFlags) && flags.Entries.Count == 1, "restore live flags");
            Equal(1, flags.Entries["FlawlessBiome"], "vanilla flag survives");
        }
        return image!;
    }

    private static T Load<T>(Image image, int levelUid = 25) where T : Mob, new()
    {
        var game = Game.Class.ME!;
        var copy = Enemy<T>();
        copy.lifeBar = new();
        copy.Data.Uid = image.Uid;
        Level.__uid = levelUid;
        var entity = HookHub.Handler<Hook_Entity.hook_unserialize>(typeof(Hook_Entity), nameof(Hook_Entity.unserialize));
        void Native(Game g, dc.hxbit.Serializer s)
        {
            g.data = new();
            foreach (var kv in image.Flags) g.data.gameFlags.set(kv.Key, kv.Value);
            entity((e, _) => (e.maxLife, e.life, e.oldLife) = (image.Max, image.Life, image.Previous), copy, s);
            Level.savedEntities.Clear();
            Level.savedEntities.Add(copy);
        }
        var hook = HookHub.Optional<Hook_Game.hook_unserialize>(typeof(Hook_Game), nameof(Hook_Game.unserialize));
        if (hook == null) Native(game, new());
        else hook(Native, game, new());
        if (LobbySession.NetRef!.IsHost)
            True(game.data.gameFlags.Entries.Keys.All(k => !k.StartsWith("TwinCells.hp1/")), "world markers consumed");
        Init(copy);
        CoopDifficultyHooks.ScaleHealth(copy);
        Level.entities.Add(copy);
        return copy;
    }

    public static void TestMobSwitchContinue(TestContext test)
    {
        int lost = 0;
        foreach (bool before in new[] { false, true })
        foreach (bool after in new[] { false, true })
        foreach (bool boss in new[] { false, true })
        {
            Host(CoopDifficulty.Hard);
            Sync(before);
            Mob original = boss ? Enemy<GardenerBoss>() : Enemy<Mob>();
            Spawn(original, 100);
            original.life = original.maxLife * 8 / 10;
            original.oldLife = original.maxLife * 7 / 10;
            var saved = Save(original);
            Host(CoopDifficulty.Hard);
            Sync(after);
            Mob loaded = boss ? Load<GardenerBoss>(saved) : Load<Mob>(saved);
            Mob fresh = boss ? Enemy<GardenerBoss>() : Enemy<Mob>();
            Spawn(fresh, 100);
            int max = after ? (boss ? 300 : 150) : 100;
            Hp(fresh, max, max);
            if ((loaded.maxLife, loaded.life, loaded.oldLife) != (max, max * 8 / 10, max * 7 / 10)) lost++;
            test.Note($"P14 boss={boss} {before}->{after} restored={loaded.maxLife}/{loaded.life}/{loaded.oldLife} fresh={max}");
            if (loaded.maxLife != saved.Max) Equal(max, loaded.lifeBar!.Max, "loaded bar");
            if (loaded is GardenerBoss gardener)
            {
                var gfx = HookHub.Handler<Hook_GardenerBoss.hook_initGfx>(typeof(Hook_GardenerBoss), nameof(Hook_GardenerBoss.initGfx));
                var hp = (gardener.maxLife, gardener.life);
                gfx(self => self.life = self.maxLife = 999, gardener);
                Hp(gardener, hp.maxLife, hp.life);
            }
        }
        Equal(0, lost, "restored vs fresh mismatches of eight");
    }

    public static void TestMobSwitchReconnect(TestContext test)
    {
        Host(CoopDifficulty.Hard);
        var mob = Enemy<Mob>();
        Spawn(mob, 100);
        mob.life = 120;
        var saved = Save(mob);
        try { Save(mob, fail: true); throw new TestFailure("writer exception swallowed"); }
        catch (IOException) { }
        CoopDifficultyHooks.EndRun("guest");
        var client = new NetNode { RemoteDifficultyMobSync = false };
        LobbySession.NetRef = client;
        CoopDifficultyHooks.BeginClientRun(client, Descriptor(CoopDifficulty.Hard));
        var replica = Load<Mob>(saved);
        Sync(false);
        Hp(replica, 150, 120);
        Host(CoopDifficulty.Hard);
        Sync(false);
        var first = Load<Mob>(saved);
        Hp(first, 100, 80);
        var second = Save(first);
        Host(CoopDifficulty.Hard);
        var rejoin = Load<Mob>(second);
        Hp(rejoin, 150, 120);
        Sync(false);
        Hp(rejoin, 100, 80);
        test.Note("P14 host/guest/host, rollback on writer fault, OFF save -> ON Continue -> live OFF");
    }

    public static void TestMobSwitchMixed(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var scaled = Enemy<Mob>();
        Spawn(scaled, 100);
        scaled.life = 90;
        // A retained entity outside the active list and an OFF spawn have
        // identical stored HP but different bases in the same snapshot.
        Sync(false);
        var native = Enemy<Mob>();
        Spawn(native, 150);
        native.life = 90;
        var image = Save(scaled, extra: native);
        Equal(3, image.Flags.Count, "vanilla plus two independent markers");
        Host(CoopDifficulty.Normal);
        Sync(false);
        Hp(Load<Mob>(image), 100, 60);
        Host(CoopDifficulty.Normal);
        var other = Load<Mob>(image with { Uid = native.__uid });
        Hp(other, 225, 135);
        Sync(false);
        Hp(other, 150, 90);
        InitLife(other, 101);
        Sync(true);
        Hp(other, 152, 152);
        var pet = Enemy<Mob>();
        pet._team = Level.teamHero;
        Spawn(pet, 25);
        Level.entities.Add(pet);
        other.life = 0;
        Sync(false);
        Hp(other, 101, 0);
        Sync(true);
        Hp(other, 152, 0);
        Hp(pet, 25, 25);
        test.Note("P14 Normal mixed 150=100x1.5 or 150x1, absolute reset, dead and friendly");
    }

    public static void TestMobSwitchUnknownImage(TestContext test)
    {
        Host(CoopDifficulty.Hard);
        var original = Enemy<Mob>();
        Spawn(original, 100);
        var saved = Save(original);
        foreach (var image in new[] { saved with { Flags = new() }, saved with { Uid = 989 },
            saved with { Max = 151 }, saved })
        {
            Host(CoopDifficulty.Hard);
            Sync(false);
            var copy = Load<Mob>(image, image == saved ? 99 : 25);
            Sync(true);
            Hp(copy, image.Max, image.Life);
        }
        Host(CoopDifficulty.Hard);
        Sync(false);
        var other = Load<Behemoth>(saved);
        Hp(other, 150, 150);
        test.Note("P14 missing metadata, wrong UID, maximum, level, type preserve effective HP");
    }

    public static void TestContinueGardenerSavedHealth(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var original = Enemy<GardenerBoss>();
        Spawn(original, 100);
        original.life = 137;
        original.oldLife = 135;
        int maximum = original.maxLife;
        var restored = Enemy<GardenerBoss>();
        restored.lifeBar = new();
        var load = HookHub.Handler<Hook_Entity.hook_unserialize>(typeof(Hook_Entity), nameof(Hook_Entity.unserialize));
        load((entity, _) =>
        {
            entity.maxLife = maximum;
            entity.life = original.life;
            entity.oldLife = original.oldLife;
        }, restored, new dc.hxbit.Serializer());

        var gfx = HookHub.Handler<Hook_GardenerBoss.hook_initGfx>(typeof(Hook_GardenerBoss), nameof(Hook_GardenerBoss.initGfx));
        gfx(_ => { }, restored); // BC0 takes neither f@9371 HP branch.
        Init(restored);
        CoopDifficultyHooks.ScaleHealth(restored);
        Hp(restored, 200, 137);
        Equal(135, restored.oldLife, "loaded oldLife");
        gfx(self => self.life = self.maxLife = 150, restored); // Reload replays the BC branch.
        Hp(restored, 200, 137);
        Equal(200, restored.lifeBar.Max, "restored bar maximum");
        test.Note("The native run observed 400 maximum at BC0");
    }

    private static RunLaunchDescriptor Descriptor(CoopDifficulty difficulty) => new(
        Guid.NewGuid(), 1, 1, 103, 1, "New", "PrisonStart", 0, 0, 0, false, 0, 0,
        0, 0, 0, "", "", 0, "PrisonStart", (int)difficulty, 0);

    public static void TestMushroomsUseSameEffectiveFactor(TestContext test)
    {
        foreach (var difficulty in new[] { CoopDifficulty.Normal, CoopDifficulty.Hard, CoopDifficulty.Easy })
        {
            var host = Host(difficulty);
            var boss = Enemy<GardenerBoss>();
            var onHost = new Mushroom { gardenerBoss = boss };
            Manager(9477).Route<Action<object>>()(onHost);
            True(host.PublishedMobSync, "host mob sync enabled");

            CoopDifficultyHooks.EndRun("switch-peer");
            var client = new NetNode();
            LobbySession.NetRef = client;
            CoopDifficultyHooks.BeginClientRun(client, Descriptor(difficulty));
            var onClient = new Mushroom { gardenerBoss = boss };
            Manager(9477).Route<Action<object>>()(onClient);
            int expected = difficulty == CoopDifficulty.Easy ? 99_990_000 : 149_985_000;
            Hp(onHost, expected, expected);
            Hp(onClient, expected, expected);
        }

        Host(CoopDifficulty.Normal);
        CoopDifficultyHooks.EndRun("late-replay");
        var late = new NetNode { RemoteDifficultyMobSync = false };
        LobbySession.NetRef = late;
        var existing = new Mushroom { gardenerBoss = Enemy<GardenerBoss>() };
        Manager(9477).Route<Action<object>>()(existing);
        Level.entities.Add(existing);
        CoopDifficultyHooks.BeginClientRun(late, Descriptor(CoopDifficulty.Normal));
        Hp(existing, 99_990_000, 99_990_000);
        late.RemoteDifficultyMobSync = true;
        CoopDifficultyHooks.ClientMobSyncChanged(late);
        MainThreadPump.Drain();
        Hp(existing, 149_985_000, 149_985_000);
        late.RemoteDifficultyMobSync = false;
        CoopDifficultyHooks.ClientMobSyncChanged(late);
        MainThreadPump.Drain();
        Hp(existing, 99_990_000, 99_990_000);
        test.Note("The native run observed Normal 2x/1x and Hard 3x/1x");
    }

    // The guest plays a room alone and his fight builds an enemy (CoopSyncFixes.Rooms.cs). The host's PC never scales that one.
    public static void TestGuestBirthTakesTheHostsFactor(TestContext test)
    {
        foreach (var (level, mobSync, max, life) in new[] { (CoopDifficulty.Easy, true, 100, 80), (CoopDifficulty.Normal, true, 150, 120),
            (CoopDifficulty.Hard, true, 150, 120), (CoopDifficulty.Normal, false, 100, 80) })
        {
            Host(level);
            CoopDifficultyHooks.EndRun("guest");
            var client = new NetNode { RemoteDifficultyMobSync = mobSync };
            LobbySession.NetRef = client;
            CoopDifficultyHooks.BeginClientRun(client, Descriptor(level));
            var born = Enemy<Mob>();
            (born.maxLife, born.life) = (100, 80);
            CoopDifficultyHooks.ScaleGuestBirth(born);
            Hp(born, max, life);
            CoopDifficultyHooks.ScaleGuestBirth(born);
            Hp(born, max, life);
        }
        test.Note("once, by the level and the mob sync of the host");
    }

    public static void TestClientProfileComesFromAdmittedDescriptor(TestContext test)
    {
        Host(CoopDifficulty.Easy);
        CoopDifficultyHooks.EndRun("switch-peer");
        var client = new NetNode { PairWorldOpen = false };
        LobbySession.NetRef = client;
        var descriptor = Descriptor(CoopDifficulty.Hard);
        int messages = MultiplayerUI.Messages.Count;
        CoopDifficultyHooks.BeginClientRun(client, descriptor);
        Equal(CoopDifficulty.Unset, CoopDifficultyHooks.Session.Run, "PAIR admission is required");
        client.PairWorldOpen = true;
        CoopDifficultyHooks.BeginClientRun(client, descriptor);
        CoopDifficultyHooks.BeginClientRun(client, descriptor);
        Equal(CoopDifficulty.Hard, CoopDifficultyHooks.Session.Run, "join uses host descriptor");
        Equal(messages + 1, MultiplayerUI.Messages.Count, "one notice on begin");
        Equal(1.5, Manager(21272).Route<Func<object, object, object, double>>()(Source, Data, Local), "local Hard hit");
    }

    public static void TestR7MetadataWriteAndRoleIsolation(TestContext test)
    {
        var path = Path.Combine(test.Need("TempDir"), "difficulty-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(path, "MSave");
        var metadata = Path.Combine(folder, "user_6.coop.json");
        Directory.CreateDirectory(folder);
        File.WriteAllText(metadata,
            """{"Version":1,"CoopId":"world-A","LastHostId":"host","LastSeed":123,"CreatedAtUtc":"created"}""");
        var previousPath = dc.tool.File.Class.PATH;
        var previousMain = Main.Class.ME;
        var previousNet = LobbySession.NetRef;
        try
        {
            dc.tool.File.Class.PATH = path;
            Main.Class.ME = new() { options = { curSlot = 6 } };
            var net = new NetNode { IsHost = true };
            LobbySession.NetRef = net;

            Equal<(int?, int?)>((null, null), MUser.GetRunOptions(), "old metadata fields are optional");
            var oldLevel = (CoopDifficulty)MUser.GetRunOptions().Difficulty.GetValueOrDefault();
            Equal(CoopDifficulty.Easy, CoopDifficultyRules.ResolveLevel(DifficultySource.ContinueOrdinary, oldLevel),
                "Alpha 4 manual slot without a difficulty keeps the original balance");
            string oldFile = File.ReadAllText(metadata);
            True(MUser.SetCoopId("world-A", "host", 123), "unchanged identity");
            Equal(oldFile, File.ReadAllText(metadata), "unchanged identity keeps early return");

            True(MUser.SetRunOptions(CoopDifficulty.Hard, 0), "options write under the same identity and seed");
            var bytes = File.ReadAllText(metadata);
            var saved = JObject.Parse(bytes);
            Equal("world-A", (string?)saved["CoopId"], "world id remains");
            Equal(123, (int)saved["LastSeed"]!, "seed remains");
            Equal(3, (int)saved["CoopDifficulty"]!, "Hard written to disk");
            Equal(0, (int)saved["CoopMode"]!, "Ordinary written to disk");
            True(MUser.SetRunOptions(CoopDifficulty.Hard, 0), "safe same-profile retry");
            Equal(bytes, File.ReadAllText(metadata), "same-profile retry keeps the file");

            net.IsHost = false;
            True(!MUser.SetRunOptions(CoopDifficulty.Easy, 0), "client cannot set run options");
            True(MUser.SetCoopId("world-A", "new-host", 456), "client updates identity details");
            Equal<(int?, int?)>((3, 0), MUser.GetRunOptions(), "client identity write preserves the saved profile");
            Main.Class.ME.options.curSlot = 7;
            Equal<(int?, int?)>((null, null), MUser.GetRunOptions(), "another slot has its own profile");
            Main.Class.ME.options.curSlot = 6;
            Equal<(int?, int?)>((3, 0), MUser.GetRunOptions(), "saved Hard rereads from disk after switching slots");
            Equal(0, Directory.GetFiles(folder, "*.tmp").Length, "atomic replacement left no temporary file");
        }
        finally
        {
            LobbySession.NetRef = previousNet;
            Main.Class.ME = previousMain;
            dc.tool.File.Class.PATH = previousPath;
        }
    }

    public static void TestDeathWormAndSidekickOwnership(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var worm = Enemy<S_HeroWorm>();
        InitLife(worm, 25);
        Hp(worm, 25, 25); // f@5078 assigns teamMob first.
        Init(worm);
        Hp(worm, 25, 25); // Also covers the explicit player-owned type.
        worm._team = Level.teamHero;
        CoopDifficultyHooks.ScaleHealth(worm);
        Hp(worm, 25, 25);

        var create = HookHub.Handler<Hook__Mob.hook_createSideKick>(typeof(Hook__Mob), nameof(Hook__Mob.createSideKick));
        var sidekick = create((_, _, _, _, _) =>
        {
            var pet = Enemy<Zombie>();
            Spawn(pet, 25);
            Hp(pet, 25, 25); // f@5076 can switch a factory-created mob after init.
            pet._team = Level.teamHero;
            return pet;
        }, Local, ZombieId, 0, 0, 0);
        CoopDifficultyHooks.ScaleHealth(sidekick);
        Hp(sidekick, 25, 25);

        // EnemyGrenadeWorm.counter and SideBomb.onTrigger use the same player-side
        // factory, then replace the worm's HP with a value derived from the hero.
        InitLife(sidekick, 100);
        Hp(sidekick, 100, 100);
        var hostile = Enemy<Zombie>();
        Spawn(hostile, 100);
        Hp(hostile, 150, 150);
        test.Note("The native run observed 38 HP for the friendly biter");
    }

    public static void TestAbsoluteResetNativeAliasAndRevive(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var mob = Enemy<Zombie>();
        Spawn(mob, 100);
        var alias = Enemy<Zombie>();
        alias.Data = mob.Data;
        alias.initDone = true;
        CoopDifficultyHooks.ScaleHealth(alias);
        Hp(alias, 150, 150);
        InitLife(alias, 75, 150); // The new vanilla maximum equals the previous effective maximum.
        Hp(mob, 225, 113);

        var revive = HookHub.Handler<Hook_Mob.hook_onTemporaryDeathRevive>(typeof(Hook_Mob), nameof(Hook_Mob.onTemporaryDeathRevive));
        revive((self, ratio) => InitLife(self, self.maxLife * ratio, self.maxLife), mob, 0.5);
        Hp(mob, 225, 113);
    }

    public static void TestInfectionAndEliteSplit(TestContext test)
    {
        Host(CoopDifficulty.Normal);
        var infection = HookHub.Handler<Hook_MobBecomesElite.hook_onCompleteSpawnElite>(
            typeof(Hook_MobBecomesElite), nameof(Hook_MobBecomesElite.onCompleteSpawnElite));
        var mob = Enemy<Zombie>();
        infection(_ =>
        {
            Spawn(mob, 100);
            InitLife(mob, 90, 180); // Elite absolute rewrite then the native ratio-based final writer.
            InitLife(mob, mob.maxLife * 0.5, mob.maxLife);
            Hp(mob, 180, 90);
        }, new MobBecomesElite());
        Hp(mob, 270, 135);

        var clone = Enemy<Zombie>();
        mob.elite = true;
        mob.eliteSkillId = new("clone");
        mob.aTarget = Local;
        Local.life = 30;
        HlAction original = () =>
        {
            Spawn(clone, 180);
            int maximum = mob.maxLife / 2;
            int life = mob.life / 2;
            InitLife(mob, life, maximum);
            InitLife(clone, life, maximum);
        };
        mob.eSpecialAtkUpdate = original;
        Manager(1019).Route<Action<object>>()(mob);
        mob.eSpecialAtkUpdate!();
        Hp(mob, 135, 68);
        Hp(clone, 135, 68);
        True(ReferenceEquals(original, mob.eSpecialAtkUpdate), "retire one-use split adapter");
    }

    public static void TestHardDamageRemovalAndForeignHandler(TestContext test)
    {
        Host(CoopDifficulty.Hard);
        var manager = Manager(21272);
        int subscriptions = manager.Handlers;
        var hit = manager.Route<Func<object, object, object, double>>();
        Equal(1.5, hit(Source, Data, Local), "Hard local hero");
        Equal(1.0, hit(Source, Data, Partner), "Hard partner");
        Equal(1, subscriptions, "Hard handler installed once");

        CoopDifficultyHooks.EndRun("title");
        Equal(0, manager.Handlers, "unsubscribed after Hard");
        // The native redirect of a used entry corrupts DCCM's return stack, and the next GC ends the game (NativeHookRoutes).
        Equal((nint)0, manager.Redirect, "a used entry is never redirected");
        Equal(1.0, manager.Route<Func<object, object, object, double>>()(Source, Data, Local), "solo baseline");
        foreach (var difficulty in new[] { CoopDifficulty.Easy, CoopDifficulty.Normal })
        {
            Host(difficulty);
            Equal(0, manager.Handlers, "neutral profile leaves damage unsubscribed");
            Equal((nint)0, manager.Redirect, "nor in a neutral profile afterwards");
            Equal(1.0, manager.Route<Func<object, object, object, double>>()(Source, Data, Local), "it calls the original");
        }

        Host(CoopDifficulty.Hard);
        Equal(1, manager.Handlers, "Hard re-arms once");
        Hook_MobAttackSource.hook_computeReduceMul foreign = (orig, source, data, target) => 2 * orig(source, data, target);
        manager.Add(foreign);
        Equal(3.0, manager.Route<Func<object, object, object, double>>()(Source, Data, Local), "foreign hook chain preserved");
        CoopDifficultyHooks.EndRun("stop-network");
        Equal(1, manager.Handlers, "foreign hook stays installed");
        Equal((nint)0, manager.Redirect, "foreign hook retains the managed route");
        Equal(2.0, manager.Route<Func<object, object, object, double>>()(Source, Data, Local), "only foreign factor remains");
        manager.Remove(foreign);
    }
}
