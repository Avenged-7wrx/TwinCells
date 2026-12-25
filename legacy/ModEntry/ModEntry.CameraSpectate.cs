using System;
using System.Diagnostics;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using TwinCells.Platform;
using dc;
using dc.en;
using dc.hxd;
using dc.tool;
using DeadCellsMultiplayerMod.UI;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private const double CameraRefollowHoldSeconds = 0.75;

        private int _spectatedRemoteCameraId;
        private int _spectatedCameraOrderIndex;
        private long _cameraRefollowUntilTicks;
        private bool _automaticDownedSpectateActive;

        private GhostHero.PosedBody?[]? _posedBodies;
        private GhostKing? _cameraFollower;
        private Entity? _followedShell;
        private NetNode? _followedSession;
        private SpectateTrace? _spectateTrace;

        // Boot.update has completed all presenters, including lifts and cinematic poses.
        // A newly allocated slot is not a pose. Walk-out starts before the slot disappears.
        private void UpdatePosedBodies()
        {
            var live = _netRole != NetRole.None && _net is { IsAlive: true } &&
                !IsRemoteKingTransitionActive && !IsRemoteKingCreationBlocked;
            if (!live && _posedBodies == null) return;
            var level = live ? me?._level : null;
            for (int i = 0; i < clients.Length; ++i)
            {
                var shell = clients[i];
                var previous = _posedBodies?[i];
                if (shell == null && previous == null) continue;
                try
                {
                    bool posed = level != null && !level.destroyed && shell != null && !shell.destroyed &&
                        ReferenceEquals(shell._level, level) && clientIds[i] > 0 && !_pendingClientDisposeTicks.ContainsKey(i) &&
                        ((shell.MotionSprite != IntPtr.Zero && shell.spr?.HashlinkPointer == shell.MotionSprite) ||
                         IsRemotePlayerDowned(clientIds[i]));
                    if (previous != null)
                    {
                        if (posed && ReferenceEquals(previous.Shell, shell)) continue;
                        previous.Restore();
                        _posedBodies![i] = null;
                    }
                    if (!posed) continue;
                    _posedBodies ??= new GhostHero.PosedBody?[clients.Length];
                    _posedBodies[i] = GhostHero.PosedBody.Begin(shell!);
                }
                catch (Exception)
                {
                    // A retiring proxy must not interrupt the other slots or camera input.
                    // Keep the original snapshot until a successful restore.
                    continue;
                }
            }
        }

        // A detached GhostKing is an Entity with the correct height, life and PAIR replica
        // identity. Its parameterless constructor passes null to Entity.set_level. Never call
        // init, set_level, set_team or CreateGhostKing here: those publish gameplay objects.
        private static class FollowerApi
        {
            internal static readonly Action<Viewport>? Stop = typeof(Viewport)
                .GetMethod("stopTracking", System.Type.EmptyTypes)?.CreateDelegate<Action<Viewport>>();
        }

        private Entity ResolveCameraFollower(Entity shell)
        {
            try
            {
                var session = _net;
                var level = me?._level;
                if (session != null && session.IsAlive && _netRole != NetRole.None &&
                    !IsRemoteKingTransitionActive && !IsRemoteKingCreationBlocked &&
                    level != null && !level.destroyed && ReferenceEquals(level, shell._level) &&
                    level.viewport != null && level.entitiesGC != null && FollowerApi.Stop != null &&
                    GhostHero.PosedBody.CanDisable &&
                    shell.spr is { } sprite && double.IsFinite(sprite.x) && double.IsFinite(sprite.y))
                {
                    if (_cameraFollower != null && (!ReferenceEquals(_followedSession, session) ||
                        !ReferenceEquals(_followedShell, shell) || !ReferenceEquals(_cameraFollower._level, level) ||
                        _cameraFollower.destroyed) && !ReleaseCameraFollower())
                        return shell;

                    if (_cameraFollower == null)
                    {
                        var follower = new GhostKing();
                        _cameraFollower = follower;
                        _followedShell = shell;
                        _followedSession = session;
                        follower._level = level; // Raw field only. Keep it out of all level collections.
                        follower._targetable = false;
                        follower.visible = false;
                        GhostHero.PosedBody.DisableMotion(follower);
                    }
                    _cameraFollower.setPosPixel(sprite.x, sprite.y);
                    return _cameraFollower;
                }
            }
            catch (Exception)
            {
                // A failed optional proxy operation falls back to the original target.
            }
            ReleaseCameraFollower();
            return shell;
        }

        internal bool ReleaseCameraFollower()
        {
            var follower = _cameraFollower;
            if (follower == null) return true;
            try
            {
                var level = follower._level;
                var view = level?.viewport;
                // track(hero) can be refused during cooldown. Clear the serialized reference
                // before destruction, even if a local hero is not available yet.
                if (view != null && ReferenceEquals(view.tracked, follower))
                {
                    FollowerApi.Stop!(view);
                    if (ReferenceEquals(view.tracked, follower)) return false;
                }
                if (level?.entitiesGC != null && !follower.destroyed)
                {
                    follower.destroy();
                    follower.dispose(); // Removes only this entry. Do not run level-wide GC.
                    follower._level = null!;
                }
                _cameraFollower = null;
                _followedShell = null;
                _followedSession = null;
                return true;
            }
            catch (Exception)
            {
                // Retry from the boot tick. Never destroy a possibly tracked target.
                return false;
            }
        }

        private sealed class SpectateTrace
        {
            // realX/Y include viewport clamping and offsets. Bind neither getter in player runs.
            private static readonly Func<Viewport, double>? X = ReadAxis("realX"), Y = ReadAxis("realY");
            private static Func<Viewport, double>? ReadAxis(string axis) =>
                typeof(Viewport).GetProperty(axis)?.GetMethod?.CreateDelegate<Func<Viewport, double>>();

            private struct Histogram
            {
                private double _x, _y;
                private int _still, _one, _two, _four, _over;
                internal void Sample(double x, double y, bool first)
                {
                    double dx = x - _x, dy = y - _y;
                    _x = x;
                    _y = y;
                    if (first) return;
                    double d2 = dx * dx + dy * dy;
                    if (d2 == 0) ++_still;
                    else if (d2 <= 1) ++_one;
                    else if (d2 <= 4) ++_two;
                    else if (d2 <= 16) ++_four;
                    else ++_over;
                }

                internal string Take()
                {
                    string bins = $"{_still}/{_one}/{_two}/{_four}/{_over}";
                    _still = _one = _two = _four = _over = 0;
                    return bins;
                }
            }

            private Histogram _camera, _body, _sprite;
            private Entity? _target;
            private Viewport? _view;
            private long _start;
            private int _steps;

            internal void Sample(ModEntry owner, Entity shell, Viewport view, Entity target)
            {
                if (X == null || Y == null || shell.spr is not { } spr) { _target = null; return; }
                double x = X(view), y = Y(view), sx = spr.x, sy = spr.y;
                int cx = target.cx, cy = target.cy;
                double xr = target.xr, yr = target.yr;
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(sx) ||
                    !double.IsFinite(sy) || !double.IsFinite(xr) || !double.IsFinite(yr))
                {
                    _target = null;
                    return;
                }
                long now = Stopwatch.GetTimestamp();
                bool first = !ReferenceEquals(target, _target) || !ReferenceEquals(view, _view);
                if (first)
                {
                    _target = target;
                    _view = view;
                    _start = now;
                    _steps = 0;
                    _camera = _body = _sprite = default;
                }
                _camera.Sample(x, y, first);
                _body.Sample(24 * (cx + xr), 24 * (cy + yr), first);
                _sprite.Sample(sx, sy, first);
                if (first) return;
                ++_steps;
                if (now - _start < 5 * Stopwatch.Frequency) return;
                var format = System.Globalization.CultureInfo.InvariantCulture;
                owner.Logger.Information(SwitchTable.Partner.Steps, owner._spectatedRemoteCameraId,
                    ReferenceEquals(target, shell) ? 0 : 1, string.Create(format, $"{x:F3},{y:F3}"),
                    string.Create(format, $"{cx},{cy},{xr:F5},{yr:F5}"), string.Create(format, $"{sx:F3},{sy:F3}"),
                    _steps, _camera.Take(), _body.Take(), _sprite.Take());
                _steps = 0;
                _start = now;
            }
        }

        private void SampleSpectateFrame()
        {
            try
            {
                if (_spectatedRemoteCameraId > 0 && _netRole != NetRole.None &&
                    TryGetClientIndex(_net?.id ?? 0, _spectatedRemoteCameraId, out var slot) &&
                    clients[slot] is { } shell && me?._level?.viewport is { } view &&
                    view.tracked is { } target && (ReferenceEquals(target, shell) || ReferenceEquals(target, _cameraFollower)))
                {
                    (_spectateTrace ??= new SpectateTrace()).Sample(this, shell, view, target);
                    return;
                }
            }
            catch (Exception)
            {
                // Drop the window on a failed read instead of synthesizing a step.
            }
            _spectateTrace = null;
        }

        // The camera follows the partner only while the local player is down. A manual switch on comma, period and Delete
        // moved the view away from a living player in a fight, with nothing on the screen that named the key.
        private void ProcessCameraSpectateInput()
        {
            if (SwitchTable.Partner.BodyOff) UpdatePosedBodies();
            if (_cameraFollower != null && (_spectatedRemoteCameraId <= 0 || _netRole == NetRole.None ||
                _net == null || !_net.IsAlive || !ReferenceEquals(_net, _followedSession)))
                ReleaseCameraFollower();

            MaintainAutomaticDownedSpectate();
            EnsureSpectatedRemoteCameraStillValid();
            MaintainLocalCameraRefollow();

            if (_spectatedRemoteCameraId > 0)
                TrackPreferredCameraTarget(immediate: false);
            if (SwitchTable.Partner.Probe) SampleSpectateFrame();
        }

        internal static Entity? ResolvePreferredCameraTarget(Entity? localFallback)
        {
            var instance = Instance;
            return instance?.ResolvePreferredCameraTargetCore(localFallback) ?? localFallback;
        }

        internal static bool IsSpectatingRemoteCamera()
        {
            return Instance != null && Instance._spectatedRemoteCameraId > 0;
        }

        private Entity? ResolvePreferredCameraTargetCore(Entity? localFallback)
        {
            if (_spectatedRemoteCameraId > 0 &&
                TryResolveRemoteCameraTarget(_spectatedRemoteCameraId, out var remoteTarget))
            {
                if (SwitchTable.Partner.Follow && remoteTarget != null)
                    return ResolveCameraFollower(remoteTarget);
                return remoteTarget;
            }

            if (_spectatedRemoteCameraId > 0)
            {
                _spectatedRemoteCameraId = 0;
                _spectatedCameraOrderIndex = 0;
            }

            if (_cameraFollower != null) ReleaseCameraFollower();
            return localFallback ?? ResolveDefaultLocalCameraTarget();
        }

        private Entity? ResolveDefaultLocalCameraTarget()
        {
            return me;
        }

        private void EnsureSpectatedRemoteCameraStillValid()
        {
            if (_spectatedRemoteCameraId <= 0)
                return;

            if (TryResolveRemoteCameraTarget(_spectatedRemoteCameraId, out _))
                return;

            var previousTargetId = _spectatedRemoteCameraId;
            _spectatedRemoteCameraId = 0;
            _spectatedCameraOrderIndex = 0;
            RequestLocalCameraRefollow($"spectate-invalid:{previousTargetId}");
        }

        private void MaintainAutomaticDownedSpectate()
        {
            var shouldAutoSpectate = _netRole != NetRole.None && _localFakeDead && me != null;
            if (!shouldAutoSpectate)
            {
                if (!_automaticDownedSpectateActive)
                    return;

                var previousTargetId = _spectatedRemoteCameraId;
                _automaticDownedSpectateActive = false;
                _spectatedRemoteCameraId = 0;
                _spectatedCameraOrderIndex = 0;
                RequestLocalCameraRefollow($"auto-spectate-ended:{previousTargetId}");
                Logger.Information("[NetMod][Spectate] automatic downed spectate ended; camera restored to local player");
                return;
            }

            if (!_automaticDownedSpectateActive)
            {
                _automaticDownedSpectateActive = true;
                _cameraRefollowUntilTicks = 0;
            }

            // Keep a target that is still valid.
            if (_spectatedRemoteCameraId > 0 &&
                TryResolveRemoteCameraTarget(_spectatedRemoteCameraId, out _))
            {
                return;
            }

            var previousInvalidTargetId = _spectatedRemoteCameraId;
            _spectatedRemoteCameraId = 0;
            _spectatedCameraOrderIndex = 0;

            if (!TryFindFirstLivingRemoteCameraTarget(out var targetId, out var targetOrderIndex))
            {
                // When everyone is down, keep the local corpse view until the synchronized restart
                // instead of issuing a viewport.track call every frame.
                if (previousInvalidTargetId > 0)
                    RequestLocalCameraRefollow($"auto-spectate-no-living-target:{previousInvalidTargetId}");
                return;
            }

            _spectatedRemoteCameraId = targetId;
            _spectatedCameraOrderIndex = targetOrderIndex;
            _cameraRefollowUntilTicks = 0;
            TrackPreferredCameraTarget(immediate: true, forceTrack: true);
            Logger.Information("[NetMod][Spectate] automatic downed spectate following remote player {RemoteId}", targetId);
        }

        private bool TryFindFirstLivingRemoteCameraTarget(out int targetId, out int targetOrderIndex)
        {
            targetId = 0;
            targetOrderIndex = 0;
            var orderIndex = 0;

            for (var i = 0; i < clientIds.Length; i++)
            {
                var remoteId = clientIds[i];
                if (remoteId <= 0)
                    continue;
                if (!TryResolveRemoteCameraTarget(remoteId, out _))
                    continue;

                targetId = remoteId;
                targetOrderIndex = orderIndex;
                return true;
            }

            return false;
        }

        private void MaintainLocalCameraRefollow()
        {
            if (_cameraRefollowUntilTicks == 0)
                return;

            var now = Stopwatch.GetTimestamp();
            if (now >= _cameraRefollowUntilTicks)
            {
                _cameraRefollowUntilTicks = 0;
                return;
            }

            TrackLocalCameraTarget(immediate: false, forceTrack: true);
        }

        private void RequestLocalCameraRefollow(string _)
        {
            if (_cameraFollower != null) ReleaseCameraFollower();
            _cameraRefollowUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * CameraRefollowHoldSeconds);
            TrackLocalCameraTarget(immediate: true, forceTrack: true);
        }

        private void TrackPreferredCameraTarget(bool immediate, bool forceTrack = false)
        {
            var target = ResolvePreferredCameraTargetCore(localFallback: null);
            TryTrackCameraTarget(target, immediate, forceTrack);
        }

        private void TrackLocalCameraTarget(bool immediate, bool forceTrack = false)
        {
            var target = ResolveDefaultLocalCameraTarget();
            TryTrackCameraTarget(target, immediate, forceTrack);
        }

        private void TryTrackCameraTarget(Entity? target, bool immediate, bool forceTrack)
        {
            var viewport = me?._level?.viewport ?? game?.curLevel?.viewport;
            if (viewport == null)
                return;

            if (!IsUsableCameraEntity(target))
                return;

            try
            {
                if ((forceTrack || immediate || !ReferenceEquals(viewport.tracked, target)) &&
                    (immediate || !SceneAimsCamera()))
                    viewport.track(target, immediate);
            }
            catch
            {
            }
        }

        private bool TryResolveRemoteCameraTarget(int remoteId, out Entity? target)
        {
            target = null;
            if (remoteId <= 0)
                return false;
            if (IsRemotePlayerDowned(remoteId))
                return false;

            var localId = _net?.id ?? 0;
            if (!TryGetClientIndex(localId, remoteId, out var index))
                return false;
            if (index < 0 || index >= clients.Length)
                return false;
            if (_pendingClientDisposeTicks.ContainsKey(index))
                return false;

            var client = clients[index];
            if (!IsUsableCameraEntity(client))
                return false;

            var localLevelId = GetCurrentLevelId();
            var remoteLevelId = client?._level?.map?.id?.ToString();
            if (!string.IsNullOrWhiteSpace(localLevelId) &&
                !string.IsNullOrWhiteSpace(remoteLevelId) &&
                !string.Equals(localLevelId, remoteLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            target = client;
            return true;
        }

        private static bool IsUsableCameraEntity(Entity? entity)
        {
            if (entity == null)
                return false;

            try
            {
                return !entity.destroyed && entity._level != null;
            }
            catch
            {
                return false;
            }
        }

    }
}
