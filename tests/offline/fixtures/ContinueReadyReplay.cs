using System;
using dc.en;
using ModCore.Events.Interfaces.Game.Hero;

// Managed stand-ins for the native observations used by the extracted readiness methods.
namespace dc.en
{
    sealed class Hero
    {
        public nint HashlinkPointer;
        public bool destroyed, awake = true, initDone, _targetable;
        public dc.pr.Level? _level;
        public Cooldown? cd = new();
    }

    sealed class Cooldown { public object? fastCheck = new(); }
}

namespace dc.pr
{
    sealed class Game
    {
        public nint HashlinkPointer;
        public object? user = new(), controller = new(), curCine;
        public GameData? data;
        public Hero? hero;
        public Level? curLevel;

        public static class Class { public static Game? ME; }
    }

    sealed class GameData { public int gameSeed; }
    sealed class Map { public string? id; }

    sealed class Level
    {
        public Game? Owner;
        public Map? map;
        public int OwnerReads;
        public Game? game { get { OwnerReads++; return Owner; } }
    }
}

namespace ModCore.Modules
{
    sealed class Game
    {
        public static Game Instance { get; } = new();
        public Hero? HeroInstance;
    }
}

namespace ModCore.Events.Interfaces.Game.Hero
{
    interface IOnHeroUpdate { void OnHeroUpdate(double dt); }
}

namespace TwinCells.Startup
{
    static class StartupGate { public static bool Blocked => false; }
}

namespace TwinCells.Pairs
{
    // This PT3R replay exercises the manual-slot path. Pair restoration uses its own proxy fixture.
    static class PairMode { public static bool Enabled => false; }
    static class PairNativeIO
    {
        public static bool Ready(dc.pr.Game game, Hero hero) => throw new InvalidOperationException("Pair restore outside pair mode");
        public static void AdvanceConfirmation() { }
    }
    static class PairNativeDrops
    {
        public static void Ready(dc.pr.Game game, Hero hero) => throw new InvalidOperationException("Pair drops outside pair mode");
    }
}

enum NetRole { None, Host, Client }
enum PendingLaunchAction { LoadSave }
record LaunchIntent(PendingLaunchAction Action);

sealed class NetNode
{
    public bool AwaitingContinuedWorld, AwaitingReadyHero, RestartPending;
    public dc.pr.Game? ManualRestartDepartingWorld, LastLiveWorld;
    public int? HostBossRune;
}

static class GameDataSync
{
    internal static void SendBossRune(object user, NetNode net) => net.HostBossRune = 0;
}

static class RuntimeHitchWatch
{
    internal readonly struct Timer : IDisposable { public void Dispose() { } }
    internal static Timer MeasureHero() => default;
}

static class ReviveInput
{
    internal static void ReleaseInteractAfterRevive(Hero? hero) { }
}

static class RunLaunchCoordinator
{
    internal static LaunchIntent GetPendingLaunchIntent() => new(PendingLaunchAction.LoadSave);
}

static partial class LobbySession
{
    internal static NetNode NetRef = null!;
    internal static int Commits, Marks, CommittedSeed;
    internal static string? CommittedLevel;
    internal static int ReadBossCellsForLaunch() => 0;
    internal static int ResolveSaveSlotNumber(object? slot) => 1;

    internal static bool CommitHostContinuedRun(NetNode net, int seed, string level, int bossCells, int saveSlot)
    {
        Commits++;
        CommittedSeed = seed;
        CommittedLevel = level;
        return true;
    }

    internal static void MarkInRun() => Marks++;
}

public sealed record ContinueReplayResult(
    int ReadyTicks, int FirstReadyTick, int Marks, int Commits, bool WaitingForHero, bool WaitingForWorld);

public partial class ModEntry : IOnHeroUpdate
{
    // The extracted hero update also samples the optional QA level-load trace.
    // This replay exercises the Continue readiness path with tracing inactive.
    private sealed class LevelLoad { public long WorldEnd, GenEnd; public NetNode? Connection; public string Target = ""; }
    private static bool s_traceLevelLoads;
    private LevelLoad? _levelLoad, _playerLoad;
    private static void SampleInput(Hero hero) => throw new InvalidOperationException("Trace unexpectedly active in the Continue readiness replay");
    private static string GetCurrentLevelId() => Room;
    private static void CompletePlayerLevel(string target) => throw new InvalidOperationException("No level load is announced in this replay");
    private void ObserveLevelControl(LevelLoad load, dc.pr.Game game, Hero hero) =>
        throw new InvalidOperationException("Trace unexpectedly active in the Continue readiness replay");

    private const string Room = "PrisonCourtyard";
    private static NetNode? _net;
    private static Hero? me;
    private dc.pr.Game? game, _ghostOwnerGame;
    private Hero? _ghostOwnerHero;
    private object? _ghost;
    private NetRole _netRole;
    internal bool _cutIntroDue; // MarkReadyHero asks for the repair of a cut boss intro, Test-StoryScenes covers it

    private static void ApplyDebugHeroRuntimeOptions() { }
    private static void ClearReviveHints() { }
    private void DisposeCoopGhostRuntime() => _ghost = null;

    private static ModEntry Create(nint pointer, int seed, bool host)
    {
        var live = new dc.pr.Game { HashlinkPointer = pointer, data = new() { gameSeed = seed } };
        var level = new dc.pr.Level { Owner = live, map = new() { id = Room } };
        live.hero = new Hero { _level = level, HashlinkPointer = pointer + 10 };
        live.curLevel = level;
        dc.pr.Game.Class.ME = live;
        ModCore.Modules.Game.Instance.HeroInstance = live.hero;
        me = null;
        _net = LobbySession.NetRef = new() { AwaitingContinuedWorld = host };
        LobbySession.Commits = LobbySession.Marks = 0;
        return new ModEntry { game = live, _netRole = host ? NetRole.Host : NetRole.Client };
    }

    public static ContinueReplayResult Replay(bool host, long pointer, int seed, int pendingReads, int[] tickWindows)
    {
        var entry = Create((nint)pointer, seed, host);
        var live = entry.game!;
        var hero = live.hero!;
        var level = hero._level!;
        entry.OnHeroInit();
        for (int i = 1; i < pendingReads; i++)
            ((IOnHeroUpdate)entry).OnHeroUpdate(0);
        Check(_net!.AwaitingReadyHero && _net.LastLiveWorld == null && LobbySession.Commits == 0 && LobbySession.Marks == 0,
            "The pre-init samples must arm the retry without marking the run.");

        hero.initDone = true;
        level.Owner = new() { HashlinkPointer = live.HashlinkPointer };
        int ticks = 0, readyTicks = 0, firstReadyTick = -1;
        foreach (int window in tickWindows)
        {
            for (int i = 0; i < window; i++)
            {
                if (IsHeroRuntimeReadyForCoop(live, hero))
                    readyTicks++;
                ((IOnHeroUpdate)entry).OnHeroUpdate(0);
                if (LobbySession.Marks > 0 && firstReadyTick < 0)
                    firstReadyTick = ticks;
                ticks++;
            }
        }

        Check(ReferenceEquals(_net.LastLiveWorld, live), "The ready Continue world must own the next pause restart.");
        if (LobbySession.Commits != 0)
            Check(LobbySession.CommittedSeed == seed && LobbySession.CommittedLevel == Room, "Published a different saved world.");

        return new(readyTicks, firstReadyTick, LobbySession.Marks, LobbySession.Commits,
            _net.AwaitingReadyHero, _net.AwaitingContinuedWorld);
    }

    public static void CheckOwnerGuards()
    {
        var entry = Create(101, 42, true);
        var live = entry.game!;
        var hero = live.hero!;
        var level = hero._level!;
        hero.initDone = true;
        Check(IsHeroRuntimeReadyForCoop(live, hero), "Original owner rejected.");
        Check(level.OwnerReads == 1, "The readiness check read the native owner more than once.");
        level.Owner = null;
        Check(IsHeroRuntimeReadyForCoop(live, hero), "Optional owner rejected.");
        level.Owner = new() { HashlinkPointer = 102 };
        Check(!IsHeroRuntimeReadyForCoop(live, hero), "Foreign native owner accepted.");
        level.Owner.HashlinkPointer = live.HashlinkPointer = IntPtr.Zero;
        Check(!IsHeroRuntimeReadyForCoop(live, hero), "Distinct zero-pointer owners accepted.");

        level.Owner.HashlinkPointer = live.HashlinkPointer = 101;
        Check(IsHeroRuntimeReadyForCoop(live, hero), "Same native owner rejected.");
        hero.cd!.fastCheck = null;
        Check(!IsHeroRuntimeReadyForCoop(live, hero), "Alias bypassed the cooldown guard.");
        hero.cd.fastCheck = new object();
        live.curLevel = new() { map = new() { id = "PrisonStart" } };
        Check(!IsHeroRuntimeReadyForCoop(live, hero), "Alias bypassed the map guard.");
        live.curLevel = level;

        foreach (var role in new[] { NetRole.Host, NetRole.Client })
        {
            entry._netRole = role;
            entry._ghostOwnerHero = hero;
            entry._ghost = new object();
            entry._ghostOwnerGame = level.Owner;
            entry.EnsureCoopRuntimeBootstrap();
            Check(entry._ghost != null, $"Ghost runtime was discarded for a {role} Game alias.");
            entry._ghostOwnerHero = new Hero { HashlinkPointer = hero.HashlinkPointer };
            entry.EnsureCoopRuntimeBootstrap();
            Check(entry._ghost != null, $"Ghost runtime was discarded for a {role} Hero alias.");
            entry._ghostOwnerGame = new() { HashlinkPointer = 102 };
            entry.EnsureCoopRuntimeBootstrap();
            Check(entry._ghost == null, $"Ghost runtime was retained for a foreign {role} Game.");
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
    }
}
