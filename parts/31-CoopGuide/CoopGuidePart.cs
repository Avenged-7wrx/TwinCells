// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using dc.cine;
using dc.en;
using dc.level;
using dc.pr;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;
using TwinCells.Pairs;
using TwinCells.Platform;

namespace TwinCells.CoopGuide;

internal sealed class CoopGuidePart : IRollbackAware
{
    [ThreadStatic] private static Level? t_startLevel;
    [ThreadStatic] private static Room? t_startRoom;
    private static CoopGuidePart? s_active;

    private readonly ModuleContext _context;
    private readonly FaultGate _gate = new("CoopGuide", FaultPolicies.Standard);
    private readonly ConcurrentDictionary<(string Stage, bool Ok), byte> _stages = new();
    private HomunculusAnal? _intro;
    private Level? _level;
    private Room? _room;
    private NetNode? _net;
    private Hero? _introHero;
    private int _bodyX, _bodyY;
    private bool _introFinished;
    private bool _hadPartner;
    private Level? _spawnedLevel;
    private CoopGuide? _guide;

    private WeakReference<NetNode>? _joinNet;
    private RunLaunchDescriptor? _joinLaunch;
    private bool _blockedJoin;

    private readonly record struct Marker(CoopGuideScope Scope, string? PairPath);
    private readonly ConcurrentDictionary<Marker, byte> _seenThisProcess = new();
    private static readonly Marker ManualMarker = new(CoopGuideScope.ManualSlot, null);
    // All submissions are from the game thread. Serialize disk operations so a
    // reset follows an earlier claim and the next arm sees the reset result.
    private Task _persistence = Task.CompletedTask;
    private Marker _marker;
    private Task<bool>? _seenRead;
    private Game? _guideGame;
    private int _highestFullyRevealed;

    internal CoopGuidePart(ModuleContext context)
    {
        _context = context;
        _gate.Sink = Log;
    }

    internal bool Running => !_gate.Tripped;
    internal static bool Listed => s_active != null;

    public void Initialize()
    {
        HookHub.AddEvent(ModuleId.CoopGuide, HookHub.Event(typeof(Hook_Level), nameof(Hook_Level.attachSpecialEquipments)),
            (Hook_Level.hook_attachSpecialEquipments)AroundStartLevel);
        HookHub.AddEvent(ModuleId.CoopGuide, HookHub.Event(typeof(Hook__HomunculusAnal), nameof(Hook__HomunculusAnal.__constructor__)),
            (Hook__HomunculusAnal.hook___constructor__)AfterIntro);
        HookHub.AddEvent(ModuleId.CoopGuide, HookHub.Event(typeof(Hook_HomunculusAnal), nameof(Hook_HomunculusAnal.onDispose)),
            (Hook_HomunculusAnal.hook_onDispose)AfterIntroDispose);
        s_active = this;
    }

    public void AfterRollback()
    {
        if (ReferenceEquals(s_active, this))
            s_active = null;
    }

    private static void AroundStartLevel(Hook_Level.orig_attachSpecialEquipments orig, Level self, Room room,
        dc.libs.Rand seed, LevelTransition transition)
    {
        var oldLevel = t_startLevel;
        var oldRoom = t_startRoom;
        t_startLevel = self;
        t_startRoom = room;
        try { orig(self, room, seed, transition); }
        finally
        {
            t_startLevel = oldLevel;
            t_startRoom = oldRoom;
        }
    }

    private static void AfterIntro(Hook__HomunculusAnal.orig___constructor__ orig, HomunculusAnal self,
        Homunculus hom, UsableBody body, bool existing, dc.String skin)
    {
        orig(self, hom, body, existing, skin);
        if (s_active is not { Running: true } part ||
            t_startLevel is not { } level || t_startRoom is not { } room)
            return;

        try { part.Arm(self, level, room, body, existing); }
        catch (Exception error) { part.Fault("intro arm", error); }
    }

    private static void AfterIntroDispose(Hook_HomunculusAnal.orig_onDispose orig, HomunculusAnal self)
    {
        orig(self);
        if (s_active is not { Running: true } part || !Same(part._intro, self))
            return;

        try { part.IntroDisposed(self); }
        catch (Exception error) { part.Fault("intro disposal", error); }
    }

    private void Arm(HomunculusAnal intro, Level level, Room room, UsableBody body, bool existing)
    {
        if (ModEntry._net is not { IsAlive: true } net)
            return;

        var levelId = level.destroyed ? null : level.map?.id?.ToString();
        if (!CoopGuideRules.CanArm(existing, levelId, Same(_spawnedLevel, level), MultiplayerSettingsStorage.GuideEnabled) ||
            !Same(body._level, level))
            return;

        Retire(CoopGuideCancelReason.Teardown);
        var pair = PairMode.Bound;
        var scope = CoopGuideRules.PersistenceScope(!PairMode.Enabled, pair != null);
        var marker = scope == CoopGuideScope.Pair ? new Marker(scope, pair!.Store.GreetingMarkerPath) : new Marker(scope, null);
        if (CoopGuideRules.SpawnSkipReason(BlocksJoin(net), seen: false) is { } skipReason)
        {
            Log($"spawn skipped reason={skipReason}");
            return;
        }
        if (scope == CoopGuideScope.None)
        {
            Log("spawn skipped reason=scope-unavailable");
            return;
        }

        // Keep the intro candidate for its dispose hook while the seen check is pending.
        // The frame adapter promotes it to armed only after consuming an unseen result.
        _marker = marker;
        _seenRead = QueuePersistence(() => ReadSeen(marker));
        _level = level;
        _room = room;
        _net = net;
        _intro = intro;
        _hadPartner = net.HasRemote;
        _bodyX = body.cx;
        _bodyY = body.cy;
        _gate.Ok();
    }

    private void IntroDisposed(HomunculusAnal intro)
    {
        _intro = null;
        if (!intro.hasSpawn || intro.hero is not { } hero)
        {
            Retire(CoopGuideCancelReason.Teardown);
            Log("spawn skipped reason=intro-no-hero");
            return;
        }

        _introHero = hero;
        _introFinished = true;
        if (_seenRead == null)
            Log("intro complete");
        _gate.Ok();
    }

    private bool BlocksJoin(NetNode net)
    {
        if (net.IsHost)
            return false;

        var launch = RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        bool sameNet = _joinNet != null && _joinNet.TryGetTarget(out var priorNet) && ReferenceEquals(net, priorNet);
        bool launchChanged = sameNet && launch != null && _joinLaunch != null && !launch.HasSameIdentity(_joinLaunch);
        if (!sameNet || launchChanged)
        {
            if (_joinNet == null)
                _joinNet = new WeakReference<NetNode>(net);
            else
                _joinNet.SetTarget(net);
            _joinLaunch = null;
        }

        _joinLaunch = launch ?? _joinLaunch;
        bool spawnPending = LobbySession._midRunJoinSpawnPending;
        bool worldJoin = !spawnPending && global::CoopSyncFixes.BlocksPrisonStartGuide(net, launch);
        _blockedJoin = CoopGuideRules.UpdateJoinLatch(_blockedJoin, sameNet, launchChanged, spawnPending, worldJoin);
        return _blockedJoin;
    }

    public void OnFrameUpdate(double dt)
    {
        if (_level == null && _spawnedLevel == null)
            return;

        try { Tick(); }
        catch (Exception error) { Fault("frame", error); }
    }

    private void Tick()
    {
        var game = Game.Class.ME;
        var current = game?.curLevel;
        if (_spawnedLevel != null && !Same(_spawnedLevel, current))
            _spawnedLevel = null;
        if (_level is not { } level)
            return;

        if (!Running || !MultiplayerSettingsStorage.GuideEnabled || game == null || game.destroyed)
        {
            Retire(CoopGuideCancelReason.Teardown);
            return;
        }

        var net = _net!;
        bool currentSession = net is { IsAlive: true } && ReferenceEquals(net, ModEntry._net);
        bool allDownRestart = currentSession && net.RestartPending && Same(net.RestartPreviousWorld, game);
        bool manualRestart = currentSession && !allDownRestart && Same(net.ManualRestartDepartingWorld, game);
        bool hasPartner = currentSession && !allDownRestart && !manualRestart && net.HasRemote;
        var retirement = CoopGuideRules.SessionRetirement(currentSession, allDownRestart, manualRestart, _hadPartner, hasPartner);
        if (retirement != CoopGuideCancelReason.None)
        {
            Retire(retirement);
            return;
        }
        _hadPartner = hasPartner;

        if (!Same(current, level) || level.destroyed)
        {
            // Native disposal can run before the frame that observes the new floor.
            // Keep the checkpoint in the part until a live destination is visible.
            if (Same(game, _guideGame) && (current == null || current.destroyed))
                return;
            if (Same(game, _guideGame) && current?.map?.id?.ToString() is { } destination && destination != "PrisonStart")
                ClaimSeen(sixthLineDisplayed: false, departedPrisonStart: true);
            Retire(CoopGuideCancelReason.Teardown);
            return;
        }

        if (_guide is { } guide)
        {
            guide.Tick(game);
            return;
        }
        if (_guideGame != null)
            return; // A disposed actor can still qualify at departure from this floor.

        if (_seenRead is { IsCompleted: false })
            return;
        if (CoopGuideRules.SpawnSkipReason(BlocksJoin(net), _seenRead?.Result == true) is { } skipReason)
        {
            Retire(CoopGuideCancelReason.Teardown);
            Log($"spawn skipped reason={skipReason}");
            return;
        }
        if (_seenRead != null)
        {
            _seenRead = null;
            Log($"intro armed room={_room!.rTemplate} body={_bodyX},{_bodyY}");
            if (_introFinished)
                Log("intro complete");
        }

        if (!_introFinished || _room == null || game.hero is not { } hero)
            return;
        if (!Same(hero, _introHero))
        {
            Retire(CoopGuideCancelReason.Teardown);
            Log("spawn skipped reason=hero-replaced");
            return;
        }

        bool restartPending = hasPartner && net.RestartPending;
        bool awaitingHero = hasPartner && !restartPending && net.AwaitingReadyHero;
        bool cinematic = false;
        if (hasPartner && !restartPending && !awaitingHero)
        {
            // Match the readiness check's fail-closed behavior on a failed native read.
            try { cinematic = game.curCine != null; }
            catch (Exception error) { StageFailed("spawn-readiness", error, "curCine"); Fault("frame", error); return; }
        }
        if (!CoopGuideRules.CanSpawn(hasPartner, restartPending, awaitingHero, cinematic) ||
            !Same(hero._level, level) || !(hero.life > 0) || ModEntry.IsLocalPlayerDowned() ||
            !ModEntry.IsHeroRuntimeReadyForCoop(game, hero))
            return;

        Spawn(game, level, _room);
    }

    private void Spawn(Game game, Level level, Room room)
    {
        var start = Stopwatch.GetTimestamp();
        string stage = "placement";
        try
        {
            if (!CoopGuidePlacement.TryFind(level, room, _bodyX, _bodyY, out int x, out int y, out string anchor))
            {
                Stage(stage, false, "no-clear-cell");
                Retire(CoopGuideCancelReason.Teardown);
                Log($"spawn skipped reason=no-clear-cell room={room.rTemplate}");
                return;
            }
            Stage(stage, true, $"cell={x},{y} anchor={anchor}");

            stage = "construct";
            // The native base constructor can register before it returns. Do not retry on this level.
            _spawnedLevel = level;
            var actor = new CoopGuide(level, room, this);
            _guide = actor;
            _guideGame = game;
            Stage(stage, true, "Npc(Level, NpcId.Sign)");

            stage = "registration";
            bool registered = CoopGuidePlacement.Contains(level.entities, actor);
            bool saved = CoopGuidePlacement.Contains(level.savedEntities, actor);
            Log($"registration savedEntities={saved}");
            if (!registered || saved)
                throw new InvalidOperationException($"entities={registered} savedEntities={saved}");
            Stage(stage, true, "entities=True savedEntities=False");

            stage = "position";
            actor.setPosCase(x, y, 0.5, 1.0);
            int facing = x > _bodyX ? -1 : 1;
            actor.dir = facing;
            if (actor.cx != x || actor.cy != y || actor.dir != facing)
                throw new InvalidOperationException($"expected {x},{y} dir={facing}, got {actor.cx},{actor.cy} dir={actor.dir}");
            Stage(stage, true, $"cell={x},{y} dir={facing}");

            stage = "init";
            actor.init();
            if (!actor.initDone || !actor.HasGuideVisuals)
                throw new InvalidOperationException($"initDone={actor.initDone} guideInitGfx={actor.HasGuideVisuals}");
            Stage(stage, true, "initDone=True guideInitGfx=True");
            Log($"spawn room={room.rTemplate} cell={x},{y} anchor={anchor} ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
            _introHero = null;
            _gate.Ok();
        }
        catch (Exception error)
        {
            StageFailed(stage, error);
            if (_spawnedLevel != null)
            {
                try { Retire(CoopGuideCancelReason.Teardown); }
                catch (Exception cleanup) { StageFailed("spawn-cleanup", cleanup); }
            }
            Fault("frame", error);
        }
    }

    internal bool HasPartner => MultiplayerSettingsStorage.GuideEnabled &&
        _net is { IsAlive: true, HasRemote: true } net && ReferenceEquals(net, ModEntry._net);

    internal void LineShown(int slot)
    {
        if (slot == CoopGuideRules.LineCount)
            ClaimSeen(sixthLineDisplayed: true, departedPrisonStart: false);
    }

    internal void LineRevealed(int slot) => _highestFullyRevealed = slot;

    private void ClaimSeen(bool sixthLineDisplayed, bool departedPrisonStart)
    {
        var marker = _marker;
        if (_net is not { } net || !HasPartner ||
            !CoopGuideRules.ShouldClaim(marker.Scope, BlocksJoin(net), _seenThisProcess.ContainsKey(marker),
                sixthLineDisplayed, departedPrisonStart, _highestFullyRevealed))
            return;

        if (_seenThisProcess.TryAdd(marker, 0))
            QueuePersistence(() => ChangeSeen(marker, seen: true));
    }

    internal static void ShowAgain(Action onCleared)
    {
        if (s_active is not { } part)
            return;

        var pair = PairMode.Bound;
        var reset = CoopGuideRules.ResetScopes(pair != null);
        var pairMarker = reset.ClearPair ? new Marker(CoopGuideScope.Pair, pair!.Store.GreetingMarkerPath) : default;
        string? pairRoot = null;
        if (reset.ClearAllPairs)
        {
            try { pairRoot = PairStore.VersionedRoot(LobbySession.GetSaveRootPath()); }
            catch (Exception error) { part.Log($"persistence failed op=clear scope=Pair error={error.GetType().Name}"); }
        }
        part.QueuePersistence(() =>
        {
            bool pairCleared = reset.ClearPair
                ? part.ChangeSeen(pairMarker, seen: false)
                : pairRoot != null && part.ClearPairMarkers(pairRoot);
            bool manualCleared = !reset.ClearManual || part.ChangeSeen(ManualMarker, seen: false);
            if (pairCleared && manualCleared)
                MainThreadPump.EnqueueMainThread(onCleared);
            return pairCleared && manualCleared;
        });

        if (part._marker.Scope != CoopGuideScope.None &&
            (part._marker == pairMarker || (reset.ClearAllPairs && part._marker.Scope == CoopGuideScope.Pair) ||
                (reset.ClearManual && part._marker == ManualMarker)))
        {
            try { part.Retire(CoopGuideCancelReason.Teardown); }
            catch (Exception error) { part.Fault("guide reset teardown", error); }
        }
    }

    private bool ClearPairMarkers(string root)
    {
        Exception? failure = null;
        try
        {
            var pairFolders = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            var markers = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchCasing = MatchCasing.CaseSensitive };
            foreach (string folder in Directory.EnumerateDirectories(root, "*", pairFolders))
            {
                if (!PairFiles.IsHash(Path.GetFileName(folder)))
                    continue;

                try
                {
                    foreach (string path in Directory.EnumerateFiles(folder, PairStore.GreetingMarkerName, markers))
                        File.Delete(path);
                    _seenThisProcess.TryRemove(new Marker(CoopGuideScope.Pair, Path.Combine(folder, PairStore.GreetingMarkerName)), out _);
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception error) { failure ??= error; }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) { failure ??= error; }

        if (failure != null)
        {
            Log($"persistence failed op=clear scope=Pair error={failure.GetType().Name}");
            return false;
        }

        foreach (var marker in _seenThisProcess.Keys)
        {
            if (marker.Scope == CoopGuideScope.Pair)
                _seenThisProcess.TryRemove(marker, out _);
        }
        return true;
    }

    private Task<bool> QueuePersistence(Func<bool> operation)
    {
        var next = _persistence.ContinueWith(_ => operation(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
        _persistence = next;
        return next;
    }

    private bool ReadSeen(Marker marker)
    {
        try
        {
            if (_seenThisProcess.ContainsKey(marker))
                return true;
            return marker.PairPath is { } path ? File.Exists(path) : MultiplayerSettingsStorage.GuideSeen;
        }
        catch (Exception error)
        {
            Log($"persistence failed op=read scope={marker.Scope} error={error.GetType().Name}");
            return true;
        }
    }

    private bool ChangeSeen(Marker marker, bool seen)
    {
        try
        {
            if (marker.PairPath is not { } path)
                MultiplayerSettingsStorage.SetGuideSeen(seen);
            else if (seen)
                PairStore.MarkGreeted(path);
            else
                File.Delete(path);
            if (!seen)
                _seenThisProcess.TryRemove(marker, out _);
            if (seen)
                Stage("seen-write", true, $"scope={marker.Scope}");
            return true;
        }
        catch (Exception error)
        {
            Log($"persistence failed op={(seen ? "write" : "clear")} scope={marker.Scope} error={error.GetType().Name}");
            if (seen)
                Stage("seen-write", false, $"scope={marker.Scope} error={error.GetType().Name}");
            return false;
        }
    }

    internal void Disposed(CoopGuide guide)
    {
        if (!ReferenceEquals(_guide, guide))
            return;

        _guide = null;
        if (!CoopGuideRules.ShouldClaim(_marker.Scope, blockedJoin: false, alreadyClaimed: _seenThisProcess.ContainsKey(_marker),
            sixthLineDisplayed: false, departedPrisonStart: true, highestFullyRevealed: _highestFullyRevealed))
            ClearBinding();
    }

    private void Retire(CoopGuideCancelReason reason)
    {
        var guide = _guide;
        ClearBinding();
        guide?.Retire(reason);
    }

    private void ClearBinding()
    {
        _intro = null;
        _introHero = null;
        _introFinished = false;
        _hadPartner = false;
        _level = null;
        _room = null;
        _net = null;
        _guide = null;
        _guideGame = null;
        _highestFullyRevealed = 0;
        _marker = default;
        _seenRead = null;
    }

    internal void Log(string text) => _context.Log(text);

    internal void Stage(string stage, bool ok, string detail)
    {
        if (_stages.TryAdd((stage, ok), 0))
            Log($"guide stage={stage} {(ok ? "ok" : "fail")} {detail}");
    }

    internal void StageFailed(string stage, Exception error, string? detail = null)
    {
        var cause = error.GetBaseException();
        Stage(stage, false, $"{detail} error={cause.GetType().Name}: {cause.Message.Replace('\r', ' ').Replace('\n', ' ')}".TrimStart());
    }

    internal void Fault(string where, Exception error)
    {
        if (_gate.Fail(where, error))
        {
            _spawnedLevel = null;
            try { Retire(CoopGuideCancelReason.Teardown); }
            catch (Exception cleanup) { Log($"teardown fault: {cleanup.GetBaseException().Message}"); }
        }
    }

    internal static bool Same(HaxeObject? first, HaxeObject? second) =>
        first != null && second != null && first.HashlinkPointer != IntPtr.Zero &&
        first.HashlinkPointer == second.HashlinkPointer;
}
