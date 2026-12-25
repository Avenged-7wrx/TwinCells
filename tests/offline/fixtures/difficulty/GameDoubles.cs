// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
global using System;
global using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using dc.en;
using TwinCells.Difficulty;

namespace dc
{
    public sealed class LifeFields
    {
        private static int s_uid;
        public int Uid = Interlocked.Increment(ref s_uid);
        public int Max, Current, Old;
    }

    public class Entity : Hashlink.IHashlinkPointer
    {
        public LifeFields Data = new();
        public int __uid => Data.Uid;
        public nint HashlinkPointer => Data.Uid;
        public int maxLife { get => Data.Max; set => Data.Max = value; }
        public int life { get => Data.Current; set => Data.Current = value; }
        public int oldLife { get => Data.Old; set => Data.Old = value; }
        public bool initDone, destroyed;
        public LifeBar? lifeBar;
    }

    public sealed class String(string value) : Entity
    {
        public static implicit operator String(string value) => new(value);
        public override string ToString() => value;
    }

    public sealed class LifeBar
    {
        public int Max;
        public void init(int max, object? option) => Max = max;
    }
}

namespace dc.haxe.ds
{
    public sealed class StringMap
    {
        public readonly Dictionary<string,int> Entries = new();
        public sealed class Keys(Dictionary<string,int> entries)
        {
            private Dictionary<string,int>.KeyCollection.Enumerator enumerator = entries.Keys.GetEnumerator();
            public Func<bool> hasNext => () => enumerator.MoveNext();
            public Func<dc.String> next => () => enumerator.Current;
        }
        public Keys keys() => new(Entries);
        public void set(dc.String key, object value) => Entries[key.ToString()] = (int)value;
        public object? get(dc.String key) => Entries.TryGetValue(key.ToString(), out var n) ? n : null;
        public bool exists(dc.String key) => Entries.ContainsKey(key.ToString());
        public bool remove(dc.String key) => Entries.Remove(key.ToString());
    }
}

namespace dc.tool { public sealed class GameData { public haxe.ds.StringMap gameFlags = new(); } }

namespace dc.hxbit { public sealed class Serializer { } }
namespace ModCore.Utilities
{
    internal static class StringUtils
    {
        internal static dc.String AsHaxeString(this string text) => new(text);
    }
}

namespace dc.pr
{
    public sealed class Level
    {
        public int __uid = 25;
        public bool destroyed;
        public nint HashlinkPointer => __uid;
        public EntityList savedEntities = new();
        public Mob? boss;
        public readonly object teamMob = new(), teamHero = new();
        public EntityList entities = new();
    }

    public sealed class EntityList : List<dc.Entity>
    {
        public int length => Count;
        public dc.Entity getDyn(int index) => this[index];
    }

    public sealed class Game
    {
        public static readonly GameClass Class = new();
        public Hero? hero;
        public Level? curLevel;
        public readonly List<Level> Retained = new();
        public Levels subLevels => new(Retained);
        public dc.tool.GameData data = new();
    }

    public sealed class Levels(List<Level> all)
    {
        public int length => all.Count;
        public Level getDyn(int index) => all[index];
    }

    public static class Hook_Game
    {
        public delegate void orig_serialize(Game game, hxbit.Serializer writer);
        public delegate void hook_serialize(orig_serialize orig, Game game, hxbit.Serializer writer);
        public static event hook_serialize? serialize;
        public delegate void orig_unserialize(Game game, hxbit.Serializer reader);
        public delegate void hook_unserialize(orig_unserialize orig, Game game, hxbit.Serializer reader);
        public static event hook_unserialize? unserialize;
    }

    public sealed class GameClass { public Game? ME; }
}

namespace dc.en
{
    public class Hero : Entity { }

    public class Mob : Entity
    {
        public pr.Level? _level;
        public object? _team;
        public dc.String? type, eliteSkillId;
        public bool elite;
        public Entity? aTarget;
        public HaxeProxy.Runtime.HlAction? eSpecialAtkUpdate;
        public tool.skill.OldSkill? Scream;
        public tool.skill.OldSkill? getOldSkill(dc.String id) => Scream;
        public void initLife(double current, int? maximum)
        {
            life = oldLife = (int)Math.Round(current, MidpointRounding.AwayFromZero);
            maxLife = maximum ?? life;
        }
    }

    public sealed class Zombie : Mob { }
}

namespace dc.en.mob
{
    public class Boss : Mob { }
    public class AmazonBase : Mob
    {
        public bool Arena;
        public bool inBossRoom() => Arena;
    }
    public sealed class Screamer : Mob { }
    public sealed class S_HeroWorm : Mob { }
    public sealed class U28_VacuumCleaner : Mob { }
}

namespace dc.en.mob.boss
{
    public sealed class GardenerBoss : Boss { }
    namespace giant
    {
        public sealed class Eye : Mob { }
        public sealed class Hand : Mob { }
    }
    public sealed class Behemoth : Boss { }
}

namespace dc.en.mob.boss.gardener
{
    public sealed class Mushroom : Entity { public GardenerBoss? gardenerBoss; }
}

namespace dc.pr.infection { public sealed class MobBecomesElite { } }
namespace dc.tool.atk { public sealed class AttackData { } }
namespace dc.tool.atk.atkSources { public sealed class MobAttackSource { } }
namespace dc.tool.bossRush { public sealed class BossRushMode { } }
namespace dc.tool.skill { public sealed class OldSkill { public HaxeProxy.Runtime.HlAction? dynOnChargeComplete; } }

internal sealed class NetNode
{
    public bool IsAlive = true, IsHost, PairWorldOpen = true;
    public static int ConnectedClientCount = 1;
    public bool RemoteDifficultyMobSync = true, PublishedMobSync = true;
    public void SendDifficultyMobSync(bool enabled) => PublishedMobSync = enabled;
}

namespace DeadCellsMultiplayerMod
{
    internal static class LobbySession { public static NetNode? NetRef; }

    internal static class MultiplayerSettingsStorage
    {
        internal static CoopDifficulty CoopDifficultyPreference = CoopDifficulty.Normal;
        private static readonly object SettingsLock = new();
        private static bool s_mobsEnabled = true;
        internal static bool EnableMobsSync
        {
            get { lock (SettingsLock) return s_mobsEnabled; }
            set { lock (SettingsLock) s_mobsEnabled = value; }
        }
        internal static double MobsHpMultiplier = 1.0, BossesHpMultiplier = 1.0;
    }

    internal sealed class ModEntry
    {
        public static ModEntry? Instance;
        internal static Hero? me;
        public readonly Logger Logger = new();
    }

    internal sealed class Logger
    {
        public void Warning(string fmt, params object[] args) { }
        public void Information(string fmt, params object[] args) { }
    }

    internal static class MainThreadPump
    {
        public static Action? Pending;
        public static void EnqueueMainThreadCoalesced(string key, Action action) => Pending = action;
        public static void Drain()
        {
            var pending = Pending;
            Pending = null;
            pending?.Invoke();
        }
    }
}

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal static class MobsSynchronization
    {
        public static void ApplyHpMultiplierToTrackedMobs() { }
        public static bool IsMobHostileToPlayers(Mob? mob) =>
            mob?._team != null && ReferenceEquals(mob._level?.teamMob, mob._team);
    }
}

namespace dc
{
    public static class Hook_Entity
    {
        public delegate void orig_unserialize(Entity self, hxbit.Serializer reader);
        public delegate void hook_unserialize(orig_unserialize orig, Entity self, hxbit.Serializer reader);
        public static event hook_unserialize? unserialize;
    }
}

namespace dc.en
{
    public static class Hook_Mob
    {
        public delegate void orig_initLife(Mob self, double life, int? maxLife);
        public delegate void hook_initLife(orig_initLife orig, Mob self, double life, int? maxLife);
        public static event hook_initLife? initLife;

        public delegate void orig_init(Mob self);
        public delegate void hook_init(orig_init orig, Mob self);
        public static event hook_init? init;

        public delegate void orig_initSkills(Mob self);
        public delegate void hook_initSkills(orig_initSkills orig, Mob self);
        public static event hook_initSkills? initSkills;

        public delegate void orig_onTemporaryDeathRevive(Mob self, double ratio);
        public delegate void hook_onTemporaryDeathRevive(orig_onTemporaryDeathRevive orig, Mob self, double ratio);
        public static event hook_onTemporaryDeathRevive? onTemporaryDeathRevive;
    }
}

namespace dc.en
{
    public static class Hook__Mob
    {
        public delegate Mob orig_createSideKick(Hero owner, dc.String type, int x, int y, int tier);
        public delegate Mob hook_createSideKick(orig_createSideKick orig, Hero owner, dc.String type, int x, int y, int tier);
        public static event hook_createSideKick? createSideKick;
    }
}

namespace dc.en.mob
{
    public static class Hook_Screamer
    {
        public delegate void orig_initSkills(Screamer self);
        public delegate void hook_initSkills(orig_initSkills orig, Screamer self);
        public static event hook_initSkills? initSkills;
    }
}

namespace dc.en.mob
{
    public static class Hook_U28_VacuumCleaner
    {
        public delegate void orig_upgrade(U28_VacuumCleaner self, int amount, HaxeProxy.Runtime.Ref<int> level, HaxeProxy.Runtime.Ref<double> multiplier, HaxeProxy.Runtime.Ref<bool> endEvolve);
        public delegate void hook_upgrade(orig_upgrade orig, U28_VacuumCleaner self, int amount, HaxeProxy.Runtime.Ref<int> level, HaxeProxy.Runtime.Ref<double> multiplier, HaxeProxy.Runtime.Ref<bool> endEvolve);
        public static event hook_upgrade? upgrade;
    }
}

namespace dc.en.mob.boss
{
    public static class Hook_GardenerBoss
    {
        public delegate void orig_initGfx(GardenerBoss self);
        public delegate void hook_initGfx(orig_initGfx orig, GardenerBoss self);
        public static event hook_initGfx? initGfx;
    }
}

namespace dc.en.mob.boss.gardener
{
    public static class Hook_Mushroom
    {
        public delegate void orig_init(Mushroom self);
        public delegate void hook_init(orig_init orig, Mushroom self);
        public static event hook_init? init;
    }
}

namespace dc.tool.bossRush
{
    public static class Hook_BossRushMode
    {
        public delegate void orig_registerBoss(BossRushMode self, Hashlink.Virtuals.virtual_applyBossRushModifier_isAlive_type_ boss);
        public delegate void hook_registerBoss(orig_registerBoss orig, BossRushMode self, Hashlink.Virtuals.virtual_applyBossRushModifier_isAlive_type_ boss);
        public static event hook_registerBoss? registerBoss;
    }
}

namespace dc.pr.infection
{
    public static class Hook_MobBecomesElite
    {
        public delegate void orig_onCompleteSpawnElite(MobBecomesElite self);
        public delegate void hook_onCompleteSpawnElite(orig_onCompleteSpawnElite orig, MobBecomesElite self);
        public static event hook_onCompleteSpawnElite? onCompleteSpawnElite;
    }
}

namespace dc.tool.atk.atkSources
{
    public static class Hook_MobAttackSource
    {
        public delegate double orig_computeReduceMul(MobAttackSource self, AttackData data, Entity target);
        public delegate double hook_computeReduceMul(orig_computeReduceMul orig, MobAttackSource self, AttackData data, Entity target);
        public static event hook_computeReduceMul? computeReduceMul;
    }
}

namespace TwinCells.UI { internal static class GameLanguage { internal static bool IsRussian() => false; } }

namespace DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI
{
    internal static class MultiplayerUI
    {
        internal static readonly List<string> Messages = new();
        internal static void PushSystemMessage(string message) => Messages.Add(message);
    }
}

namespace dc
{
    internal sealed class Main
    {
        internal static readonly MainClass Class = new();
        internal Options options = new();
    }
    internal sealed class MainClass { internal Main? ME; }
    internal sealed class Options { internal int curSlot; }
}
namespace dc.tool
{
    internal static class File
    {
        internal static readonly FileClass Class = new();
    }
    internal sealed class FileClass { internal dc.String? PATH; }
}
namespace TwinCells.Pairs
{
    internal static class PairMode
    {
        internal static bool Enabled => false;
        internal static PairSession? Bound => null;
        internal static PairSession Current => throw new InvalidOperationException("Ordinary slot fixture");
    }
    internal sealed class PairSession
    {
        internal string? CoopId { get; set; }
        internal void SetWorld(string? id) => CoopId = id;
    }
}

namespace TwinCells.Modes.SharedLoot
{
    // The difficulty fixture owns no loot native hooks; the SL4 fixture exercises their run lifetime.
    internal static class SharedLootRun
    {
        internal static void Begin(global::NetNode net) { }
        internal static void End(string reason) { }
    }
}
