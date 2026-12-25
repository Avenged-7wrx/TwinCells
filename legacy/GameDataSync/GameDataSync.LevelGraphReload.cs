using System;
using System.Collections.Generic;
using dc.cine;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.level;
using dc.pr;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync
    {
        [Flags]
        private enum LevelReloadReason
        {
            None = 0,
            GraphUpdated = 1,
            BossRuneChanged = 2,
        }

        private static readonly object _levelReloadLock = new();
        private static readonly object _pendingBossRuneReloadLock = new();
        private static readonly Dictionary<string, LevelReloadReason> _pendingLevelReloadReasons =
            new(StringComparer.Ordinal);
        private static readonly Dictionary<string, string?> _pendingLevelReloadPayloads =
            new(StringComparer.Ordinal);

        private static string? _lastLevelReloadLevelId;
        private static string? _lastLevelReloadPayload;
        private static LevelReloadReason _lastLevelReloadReason;
        private static int _lastLevelReloadBossRune;
        private static long _lastLevelReloadTick;

        private static string? _pendingBossRuneReloadLevelId;
        private static int _pendingBossRuneReloadValue;
        private static long _pendingBossRuneReloadTick;
        private static bool _hasPendingBossRuneReload;

        private const int LevelReloadThrottleMs = 3000;
        private const int PendingBossRuneReloadTtlMs = 15000;

        internal static void TryScheduleBossRuneReloadForCurrentLevel()
        {
            var currentLevelId = TryGetCurrentLevelId();
            if (string.IsNullOrWhiteSpace(currentLevelId))
                return;

            if (!HasRemoteLevelGraphCached(currentLevelId))
                return;

            ScheduleLevelReload(LobbySession.NetRef, currentLevelId, LevelReloadReason.BossRuneChanged, payload: null);
        }

        internal static void MarkPendingBossRuneReload(int bossRune)
        {
            var levelId = TryGetCurrentLevelId();
            lock (_pendingBossRuneReloadLock)
            {
                _pendingBossRuneReloadValue = bossRune;
                _pendingBossRuneReloadLevelId = levelId;
                _pendingBossRuneReloadTick = Environment.TickCount64;
                _hasPendingBossRuneReload = true;
            }
        }

        internal static void ClearPendingBossRuneReloadState()
        {
            lock (_pendingBossRuneReloadLock)
            {
                _hasPendingBossRuneReload = false;
                _pendingBossRuneReloadLevelId = null;
            }
        }

        private static bool HasPendingBossRuneReloadForLevel(string levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            lock (_pendingBossRuneReloadLock)
            {
                if (!_hasPendingBossRuneReload)
                    return false;

                if (Environment.TickCount64 - _pendingBossRuneReloadTick > PendingBossRuneReloadTtlMs)
                {
                    _hasPendingBossRuneReload = false;
                    _pendingBossRuneReloadLevelId = null;
                    return false;
                }

                if (string.IsNullOrWhiteSpace(_pendingBossRuneReloadLevelId))
                    return true;

                return string.Equals(_pendingBossRuneReloadLevelId, levelId, StringComparison.Ordinal);
            }
        }

        private static void ScheduleLevelReload(NetNode? net, string levelId, LevelReloadReason reason, string? payload)
        {
            if (string.IsNullOrWhiteSpace(levelId) || reason == LevelReloadReason.None)
                return;

            if (net == null || !net.IsAlive || net.IsHost || net.RestartPending)
                return;

            lock (_levelReloadLock)
            {
                if (net.IsSupersededNetworkSession())
                    return;
                if (_pendingLevelReloadReasons.TryGetValue(levelId, out var existing))
                    reason |= existing;
                _pendingLevelReloadReasons[levelId] = reason;

                if (!string.IsNullOrWhiteSpace(payload))
                    _pendingLevelReloadPayloads[levelId] = payload;
                else if (!_pendingLevelReloadPayloads.ContainsKey(levelId))
                    _pendingLevelReloadPayloads[levelId] = null;

                MainThreadPump.EnqueueMainThreadCoalesced("level:reload:" + levelId, () =>
                {
                    try
                    {
                        if (net.IsLiveClientOwner())
                            TryTriggerLevelReload(levelId);
                    }
                    catch (Exception ex)
                    {
                        _log?.Warning("[NetMod] Failed to process level reload for {LevelId}: {Message}", levelId, ex.Message);
                    }
                });
            }
        }

        /// <summary>
        /// In-place reloadAfterBossRuneModif keeps the current hero and only regenerates the level. It must be
        /// suppressed while the local player is downed/Game Over or a full-run restart is pending, otherwise the
        /// host's restart-level graph reloads the old downed run in place (no heal, Game Over stuck) or crashes
        /// with a Null access .curCine — instead of letting the queued launchGame restart take over.
        /// </summary>
        internal static bool ShouldSuppressClientLevelReload()
        {
            try
            {
                if (ModEntry.IsLocalPlayerDowned())
                    return true;
                if (LobbySession.IsClientRestartPending() || LobbySession.NetRef?.RestartPending == true)
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static void TryTriggerLevelReload(string graphLevelId)
        {
            if (string.IsNullOrWhiteSpace(graphLevelId))
                return;

            LevelReloadReason reason;
            string? payload;
            lock (_levelReloadLock)
            {
                if (!_pendingLevelReloadReasons.TryGetValue(graphLevelId, out reason) ||
                    reason == LevelReloadReason.None)
                {
                    _pendingLevelReloadReasons.Remove(graphLevelId);
                    _pendingLevelReloadPayloads.Remove(graphLevelId);
                    return;
                }

                _pendingLevelReloadReasons.Remove(graphLevelId);
                _pendingLevelReloadPayloads.TryGetValue(graphLevelId, out payload);
                _pendingLevelReloadPayloads.Remove(graphLevelId);
            }

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || net.IsHost)
                return;

            if (ShouldSuppressClientLevelReload())
            {
                _log?.Information("[NetMod] Skipping level reload for {LevelId}: client downed/restart pending", graphLevelId);
                return;
            }

            var hero = ModEntry.me;
            var level = hero?._level;
            if (hero == null || level == null || level.map == null)
                return;

            var currentLevelId = level.map.id?.ToString();
            if (!string.Equals(currentLevelId, graphLevelId, StringComparison.Ordinal))
                return;

            var applyBoss = (reason & LevelReloadReason.BossRuneChanged) != 0;
            var applyGraph = (reason & LevelReloadReason.GraphUpdated) != 0;

            dc.User? user = null;
            var remoteBossRune = 0;
            var bossApplies = false;
            if (applyBoss)
            {
                user = dc.Main.Class.ME?.user ?? level.game?.user;
                if (user != null &&
                    TryGetRemoteBossRune(out remoteBossRune))
                {
                    var localBossRune = GetEffectiveBossRune(user);
                    var forceByPending = ConsumePendingBossRuneReloadIfMatch(graphLevelId, remoteBossRune);
                    bossApplies = forceByPending || localBossRune != remoteBossRune;
                    if (bossApplies)
                    {
                        _log?.Information(
                            "[NetMod] Boss-rune graph reload candidate level={LevelId} local={LocalBossRune} remote={RemoteBossRune} pending={Pending}",
                            graphLevelId,
                            localBossRune,
                            remoteBossRune,
                            forceByPending);
                    }
                }
            }

            if (!bossApplies)
                applyBoss = false;

            if (!applyBoss && !applyGraph)
                return;

            // Mid-session reload regenerates via reloadAfterBossRuneModif → generateGraph apply.
            // Require a cached remote graph so Path A can bind the host layout.
            if (!HasRemoteLevelGraphCached(graphLevelId))
                return;

            if (!TryBeginLevelReload(graphLevelId, payload, applyBoss ? LevelReloadReason.BossRuneChanged : LevelReloadReason.GraphUpdated, remoteBossRune))
                return;

            var targetLevelId = ResolveReloadTargetLevelId(level, graphLevelId);
            int offsetCx;
            int offsetCy;
            if (applyBoss)
            {
                ApplyRemoteBossRune(user!, remoteBossRune);
                (offsetCx, offsetCy) = ComputeBossRuneReloadOffsets(hero, level);
                ModEntry.PrepareAndDisposeRemoteKingsForBossCellReload(
                    "client-boss-rune-reload:" + targetLevelId);
            }
            else
            {
                (offsetCx, offsetCy) = ComputeCurrentLevelReloadOffsets(hero, level);
            }

            var reload = LevelTransition.Class.reloadAfterBossRuneModif;
            if (reload == null)
            {
                _log?.Warning("[NetMod] Missing LevelTransition.reloadAfterBossRuneModif for {LevelId}", targetLevelId);
                return;
            }

            _ = reload(targetLevelId.AsHaxeString(), offsetCx, offsetCy);
            if (applyBoss)
            {
                _log?.Information(
                    "[NetMod] Triggered level reload for {LevelId} reason=BossRune offset=({OffsetCx},{OffsetCy}) bossRune={BossRune}",
                    targetLevelId,
                    offsetCx,
                    offsetCy,
                    remoteBossRune);
            }
            else
            {
                _log?.Information(
                    "[NetMod] Triggered level reload for {LevelId} reason=Graph offset=({OffsetCx},{OffsetCy})",
                    targetLevelId,
                    offsetCx,
                    offsetCy);
            }
        }

        private static bool TryBeginLevelReload(string levelId, string? payload, LevelReloadReason effectiveReason, int bossRune)
        {
            var now = Environment.TickCount64;
            lock (_levelReloadLock)
            {
                var sameLevel = string.Equals(_lastLevelReloadLevelId, levelId, StringComparison.Ordinal);
                if (sameLevel && now - _lastLevelReloadTick < LevelReloadThrottleMs)
                {
                    // Coalescing consumed both reasons. Suppress only repeats of the same request.
                    if (_lastLevelReloadReason == effectiveReason &&
                        (effectiveReason != LevelReloadReason.BossRuneChanged || _lastLevelReloadBossRune == bossRune) &&
                        string.Equals(_lastLevelReloadPayload, payload, StringComparison.Ordinal))
                        return false;
                }

                _lastLevelReloadLevelId = levelId;
                _lastLevelReloadPayload = payload;
                _lastLevelReloadReason = effectiveReason;
                _lastLevelReloadBossRune = bossRune;
                _lastLevelReloadTick = now;
                return true;
            }
        }

        private static (int OffsetCx, int OffsetCy) ComputeBossRuneReloadOffsets(Hero hero, Level level)
        {
            var heroCx = 0;
            var heroCy = 0;
            try { heroCx = hero.cx; } catch { }
            try { heroCy = hero.cy; } catch { }

            var anchorRoom = TryFindBossRuneAnchorRoom(level) ?? TryGetRoomAt(level, heroCx, heroCy);
            if (anchorRoom == null)
                return (0, 0);

            var roomX = 0;
            var roomY = 0;
            try { roomX = anchorRoom.x; } catch { }
            try { roomY = anchorRoom.y; } catch { }

            return (heroCx - roomX, heroCy - roomY);
        }

        // Both paths call reloadAfterBossRuneModif. #9938:90-110 adds these
        // offsets to the new FlaskRoom even if only the graph changed.
        private static (int OffsetCx, int OffsetCy) ComputeCurrentLevelReloadOffsets(Hero hero, Level level) =>
            ComputeBossRuneReloadOffsets(hero, level);

        // #656:1563 -> #663:133 -> #665:29..37 initially places the hero and
        // writes lastStablePt, sometimes (0,0). #9938:110 will move him again,
        // without updating that rescue point. The rebuilt map is available now.
        internal static void LandReload(Game game, dc.tool.CPoint offset, (int X, int Y) from)
        {
            if (game.hero is not { } hero || game.curLevel is not { map: { } map } level) return;
            Room? flask = null;
            Room? entrance = null;
            var rooms = map.rooms;
            for (int i = 0; rooms != null && i < rooms.length; ++i)
            {
                if (rooms.getDyn(i) is not Room room) continue;
                switch (room.rType?.ToString())
                {
                    case "FlaskRoom": flask ??= room; break; // first, as in #9938
                    case "TubeEntrance":
                    case "Entrance": entrance ??= room; break;
                }
            }

            var grid = map.collisions;
            int width = map.wid, height = map.hei;
            long cells = (long)width * height;
            if (width <= 0 || height <= 0 || cells > int.MaxValue / 4 ||
                grid == null || grid.length < cells || grid.bytes == IntPtr.Zero) return;
            int Flags(int x, int y) => System.Runtime.InteropServices.Marshal.ReadInt32(grid.bytes, (x + y * width) * 4);
            bool Free(int x, int y)
            {
                // #2057 and #3183 count out-of-bounds as a wall. It can't
                // support a landing. Require headroom and stationary ground.
                if (x < 0 || x >= width || y < 1 || y >= height - 1) return false;
                int below = Flags(x, y + 1);
                return (below & 3) != 0 && (below & 288) != 288 &&
                    (Flags(x, y) & 3) == 0 && (Flags(x, y - 1) & 3) == 0;
            }
            (int X, int Y)? Near(int x, int y)
            {
                for (int d = 0; d <= 3; d++)
                    for (int dx = -d; dx <= d; dx++)
                    {
                        int dy = d - Math.Abs(dx);
                        if (Free(x + dx, y + dy)) return (x + dx, y + dy);
                        if (dy != 0 && Free(x + dx, y - dy)) return (x + dx, y - dy);
                    }
                return null;
            }

            // #9938 moves with the first FlaskRoom. Keep that offset for
            // someone standing inside it, even if the old world cell is free.
            (int X, int Y)? landing = null;
            if (flask != null && offset.cx >= 0 && offset.cx < flask.wid && offset.cy >= 0 && offset.cy < flask.hei)
            {
                int x = flask.x + offset.cx, y = flask.y + offset.cy;
                if (Free(x, y)) landing = (x, y);
            }
            if (landing == null && Free(from.X, from.Y)) landing = from;
            if (landing == null && level.entitiesByClass?.get(11020) is ArrayObj switches)
                for (int i = 0; i < switches.length && landing == null; i++)
                    if (switches.getDyn(i) is SwitchBossRune altar) landing = Near(altar.cx, altar.cy);
            // #2400:1805..1835 may skip the switch even with an authored alcove.
            if (landing == null && flask?.markers is { } alcoves)
                for (int i = 0; i < alcoves.length && landing == null; i++)
                    if (alcoves.getDyn(i) is Marker m && m.kind?.ToString() == "FlaskAlcove")
                        landing = Near(flask.x + m.cx, flask.y + m.cy);
            // #2400:641..661 sets lastHeroCX/CY from the entrance marker.
            if (landing == null && (level.lastHeroCX != 0 || level.lastHeroCY != 0))
                landing = Near(level.lastHeroCX, level.lastHeroCY);
            if (landing == null && entrance?.markers is { } markers)
                for (int i = 0; i < markers.length && landing == null; i++)
                {
                    if (markers.getDyn(i) is not Marker marker) continue;
                    if (marker.kind?.ToString() == "SpecialEquipment")
                        landing = Near(entrance.x + marker.cx + (marker.width >> 1),
                            entrance.y + marker.cy + marker.height - 1);
                    // PrisonStart uses TubeEntrance without a lastHero cell.
                    else if (marker.kind?.ToString() == "UsableBody" && marker.customId?.ToString() == "main")
                        landing = Near(entrance.x + marker.cx, entrance.y + marker.cy);
                }
            if (landing == null && Free(hero.cx, hero.cy)) landing = (hero.cx, hero.cy);
            if (landing is not { } cell)
            {
                _log?.Warning("[NetMod] No grounded cell at reload origin, altar or entrance");
                return;
            }
            // Resolve every proxy getter before editing the native result.
            var stable = hero.lastStablePt;
            if (flask != null)
            {
                int dx = cell.X - flask.x, dy = cell.Y - flask.y;
                offset.cx = dx;
                offset.cy = dy;
            }
            else hero.setPosCase(cell.X, cell.Y, null, null);
            if (stable != null)
            {
                stable.cx = cell.X;
                stable.cy = cell.Y;
            }
        }

        private static Room? TryFindBossRuneAnchorRoom(Level level)
        {
            try
            {
                var entitiesByClass = level.entitiesByClass;
                if (entitiesByClass == null)
                    return null;

                const int switchClassId = 11020; // #38002 __eclids, also used by #14139
                var entries = entitiesByClass.get(switchClassId) as ArrayObj;
                if (entries == null)
                    return null;

                for (int i = 0; i < entries.length; i++)
                {
                    if (entries.getDyn(i) is not SwitchBossRune altar)
                        continue;

                    var room = TryGetRoomAt(level, altar.cx, altar.cy);
                    if (room != null)
                        return room;
                }
            }
            catch
            {
            }

            return null;
        }

        private static Room? TryGetRoomAt(Level level, int cx, int cy)
        {
            try
            {
                return level.map?.getRoomAt(cx, cy);
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveReloadTargetLevelId(Level level, string fallbackLevelId)
        {
            try
            {
                var levelId = level.map?.id?.ToString();
                if (!string.IsNullOrWhiteSpace(levelId))
                    return levelId;
            }
            catch
            {
            }

            return string.IsNullOrWhiteSpace(fallbackLevelId) ? "PrisonStart" : fallbackLevelId;
        }

        private static string? TryGetCurrentLevelId()
        {
            try
            {
                var levelId = ModEntry.me?._level?.map?.id?.ToString();
                if (!string.IsNullOrWhiteSpace(levelId))
                    return levelId;
            }
            catch
            {
            }

            return null;
        }

        private static bool ConsumePendingBossRuneReloadIfMatch(string graphLevelId, int remoteBossRune)
        {
            lock (_pendingBossRuneReloadLock)
            {
                if (!_hasPendingBossRuneReload)
                    return false;

                if (Environment.TickCount64 - _pendingBossRuneReloadTick > PendingBossRuneReloadTtlMs)
                {
                    _hasPendingBossRuneReload = false;
                    _pendingBossRuneReloadLevelId = null;
                    return false;
                }

                if (_pendingBossRuneReloadValue != remoteBossRune)
                    return false;

                if (!string.IsNullOrWhiteSpace(_pendingBossRuneReloadLevelId) &&
                    !string.Equals(_pendingBossRuneReloadLevelId, graphLevelId, StringComparison.Ordinal))
                {
                    return false;
                }

                _hasPendingBossRuneReload = false;
                _pendingBossRuneReloadLevelId = null;
                return true;
            }
        }

        private static void ResetLevelReloadState()
        {
            lock (_levelReloadLock)
            {
                _pendingLevelReloadReasons.Clear();
                _pendingLevelReloadPayloads.Clear();
                _lastLevelReloadLevelId = null;
                _lastLevelReloadPayload = null;
                _lastLevelReloadReason = LevelReloadReason.None;
                _lastLevelReloadBossRune = 0;
                _lastLevelReloadTick = 0;
            }
        }
    }
}
