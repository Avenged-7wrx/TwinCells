using System.Diagnostics;
using dc.en;
using dc.en.inter;
using dc.pr;
using ModCore.Utilities;
using dc;
using HaxeProxy.Runtime;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using dc.en.mob;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.AdvancedCoop;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using Hashlink.Virtuals;
using Servants = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using CutSceneIndex = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.CutSceneIndex;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private void DetectAndSendBossCine()
        {
            if (_netRole != NetRole.Host || _net == null || !_net.IsAlive)
                return;

            var currentLevelId = string.IsNullOrWhiteSpace(levelId) ? null : levelId.Trim();
            if (string.IsNullOrEmpty(currentLevelId) || !BossLevelIds.Contains(currentLevelId))
                return;
            if (IsBossCineCompleted(currentLevelId))
                return;

            var game = dc.pr.Game.Class.ME;
            var cine = game?.curCine;
            if (cine == null || cine.destroyed || !IsBossIntroCinematic(cine))
                return;

            if (TrySendBossCinePayload(BuildBossCinePayload(currentLevelId, null)))
                MarkBossCineCompleted(currentLevelId);
        }

        private bool TrySendBossCinePayload(string payload)
        {
            if (_netRole == NetRole.None || _net == null || !_net.IsAlive)
                return false;

            if (!TryParseBossCinePayload(payload, out var levelId, out var _, out var _, out var _, out var _, out var _, out var _, out var _))
                return false;

            if (IsBossCineCompleted(levelId))
                return false;

            if (IsBossCineSendSuppressed(levelId))
                return false;

            var now = Stopwatch.GetTimestamp();
            var cooldownTicks = (long)(Stopwatch.Frequency * BossCineSendCooldownSeconds);
            if (_lastBossCineSentLevelId == levelId && now - _lastBossCineSentTick < cooldownTicks)
                return false;

            _lastBossCineSentLevelId = levelId;
            _lastBossCineSentTick = now;
            _net.SendBossCine(payload);
            return true;
        }

        private string BuildBossCinePayload(string levelId, string? genericEventId)
        {
            double? x = null;
            double? y = null;
            int? dir = null;
            if (me != null)
            {
                TryCaptureBossCineHeroPosition(me, out x, out y, out dir);
            }

            return BuildBossCinePayload(levelId, genericEventId, x, y, dir, null, null, null);
        }

        private string BuildBossCinePayload(string levelId, string? genericEventId, double? x, double? y, int? dir)
        {
            return BuildBossCinePayload(levelId, genericEventId, x, y, dir, null, null, null);
        }

        private string BuildBossCinePayload(
            string levelId,
            string? genericEventId,
            double? x,
            double? y,
            int? dir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            var safeLevelId = string.IsNullOrWhiteSpace(levelId)
                ? string.Empty
                : levelId.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();
            if (string.IsNullOrEmpty(safeLevelId))
                return string.Empty;

            var safeEventId = string.IsNullOrWhiteSpace(genericEventId)
                ? string.Empty
                : genericEventId.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();

            if (!x.HasValue || !y.HasValue)
                return string.IsNullOrEmpty(safeEventId) ? safeLevelId : $"{safeLevelId}|{safeEventId}";

            var resolvedFinalX = finalX ?? x.Value;
            var resolvedFinalY = finalY ?? y.Value;
            var resolvedFinalDir = finalDir ?? dir ?? 0;

            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{safeLevelId}|{safeEventId}|{x.Value}|{y.Value}|{dir ?? 0}|{resolvedFinalX}|{resolvedFinalY}|{resolvedFinalDir}");
        }

        private static bool TryParseBossCinePayload(
            string? payload,
            out string levelId,
            out string? genericEventId,
            out double? snapX,
            out double? snapY,
            out int? snapDir,
            out double? finalX,
            out double? finalY,
            out int? finalDir)
        {
            levelId = string.Empty;
            genericEventId = null;
            snapX = null;
            snapY = null;
            snapDir = null;
            finalX = null;
            finalY = null;
            finalDir = null;

            if (string.IsNullOrWhiteSpace(payload))
                return false;

            var normalized = payload
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal)
                .Trim();
            if (normalized.Length == 0)
                return false;

            var parts = normalized.Split('|');
            if (parts.Length == 0)
                return false;

            levelId = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            if (parts.Length >= 2)
            {
                var eventId = parts[1].Trim();
                if (eventId.Length > 0)
                    genericEventId = eventId;
            }

            if (parts.Length >= 4)
            {
                if (double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedX))
                    snapX = parsedX;
                if (double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedY))
                    snapY = parsedY;
            }

            if (parts.Length >= 5 &&
                int.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedDir))
            {
                snapDir = parsedDir;
            }

            if (parts.Length >= 7)
            {
                if (double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalX))
                    finalX = parsedFinalX;
                if (double.TryParse(parts[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalY))
                    finalY = parsedFinalY;
            }

            if (parts.Length >= 8 &&
                int.TryParse(parts[7], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedFinalDir))
            {
                finalDir = parsedFinalDir;
            }

            // A present coordinate must be a wire coordinate (NetNode.IsWireCoord), as in every NetNode parser.
            static bool Coord(double? v) => v is not { } d || double.IsFinite(d) && System.Math.Abs(d) <= 1e7;
            return Coord(snapX) && Coord(snapY) && Coord(finalX) && Coord(finalY);
        }

        private static void TryCaptureBossCineHeroPosition(Hero? hero, out double? x, out double? y, out int? dir)
        {
            x = null;
            y = null;
            dir = null;

            if (hero == null)
                return;

            if (hero.spr != null)
            {
                x = hero.spr.x;
                y = hero.spr.y;
            }
            else
            {
                x = hero.get_targetSprPosX();
                y = hero.get_targetSprPosY();
            }

            dir = hero.dir;
        }

        private void ApplyReceivedBossCine()
        {
            var net = _net;
            if (net == null || !net.IsAlive)
            {
                _pendingBossCineApplyByLevel.Clear();
                _suppressBossCineEchoByLevel.Clear();
                _completedBossCineLevels.Clear();
                _appliedBossHeroTeleportLevels.Clear();
                return;
            }

            if (_netRole == NetRole.Host && levelId == "Lighthouse") Servants.ServantProgress(net);
            if (net.TryConsumeBossCineLevelIds(out var levelIds) && levelIds.Count > 0)
            {
                try
                {
                    var defaultExpiry = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossCineApplyPendingTtlSeconds);
                    for (int i = 0; i < levelIds.Count; i++)
                    {
                        var receivedPayload = levelIds[i];
                        if (!TryParseBossCinePayload(receivedPayload, out var receivedLevelId, out var receivedGenericEventId,
                            out var receivedSnapX, out var receivedSnapY, out var receivedDir,
                            out var receivedFinalX, out var receivedFinalY, out var receivedFinalDir))
                            continue;
                        if (receivedGenericEventId?.StartsWith('@') == true)
                        {
                            ReceiveHostScene(net, receivedLevelId, receivedGenericEventId);
                            continue;
                        }

                        ClearBossCineCompleted(receivedLevelId);
                        if (!string.IsNullOrWhiteSpace(receivedGenericEventId) && receivedSnapX.HasValue && receivedSnapY.HasValue)
                            SuppressBossCineSend(receivedLevelId);

                        var normalized = receivedPayload
                            .Replace("\r", string.Empty, StringComparison.Ordinal)
                            .Replace("\n", string.Empty, StringComparison.Ordinal)
                            .Trim();

                        if (_pendingBossCineApplyByLevel.TryGetValue(normalized, out var old))
                            _pendingBossCineApplyByLevel[normalized] = old with { Expiry = System.Math.Max(old.Expiry, defaultExpiry) };
                        else
                            _pendingBossCineApplyByLevel[normalized] = (defaultExpiry, receivedLevelId, receivedGenericEventId,
                                receivedSnapX, receivedSnapY, receivedDir, receivedFinalX, receivedFinalY, receivedFinalDir);
                    }
                }
                finally
                {
                    NetNode.ReleaseConsumedList(levelIds);
                }
            }

            FollowHostToClockTower(net);
            if (_pendingBossCineApplyByLevel.Count == 0)
                return;

            var now = Stopwatch.GetTimestamp();
            var currentLevelId = string.IsNullOrWhiteSpace(levelId) ? string.Empty : levelId.Trim();
            List<string>? remove = null;
            foreach (var kv in _pendingBossCineApplyByLevel)
            {
                var pendingPayload = kv.Key;
                var (expiryTicks, pendingLevelId, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir) = kv.Value;
                if (now >= expiryTicks)
                {
                    (remove ??= new List<string>()).Add(pendingPayload);
                    continue;
                }

                if (string.IsNullOrEmpty(currentLevelId) ||
                    !string.Equals(pendingLevelId, currentLevelId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var triggered =
                    !string.IsNullOrWhiteSpace(genericEventId) &&
                    snapX.HasValue &&
                    snapY.HasValue
                        ? TrySyncBossCinematicFromLocalTrigger(pendingLevelId, genericEventId)
                        : TryTriggerBossCinematic(pendingLevelId, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir);

                if (triggered)
                {
                    MarkBossCineCompleted(pendingLevelId);
                    SuppressBossCineSend(pendingLevelId);
                    (remove ??= new List<string>()).Add(pendingPayload);
                }
            }

            if (remove == null || remove.Count == 0)
                return;

            for (int i = 0; i < remove.Count; i++)
                _pendingBossCineApplyByLevel.Remove(remove[i]);
        }

        private (NetNode Source, long World, string Arena, BossHeroTeleportEvent Placement)? _heldBossHeroTeleport;

        private void ApplyReceivedBossHeroTeleport()
        {
            var net = _net;
            if (net == null || !net.IsAlive || net.IsHost)
            {
                _heldBossHeroTeleport = null;
                return;
            }

            // Both the receive queue and an unreleased batch block a Shared Loot save.
            // Hold only the newest non-self placement on the game thread while downed.
            var world = net.BossPlacementWorld;
            if (net.TryConsumeBossHeroTeleportEvents(out var teleports))
            {
                try
                {
                    for (int i = teleports.Count - 1; i >= 0; --i)
                    {
                        var placement = teleports[i];
                        if (placement.UserId > 0 && placement.UserId == net.id)
                            continue;
                        _heldBossHeroTeleport = (net, world, levelId?.Trim() ?? string.Empty, placement);
                        break;
                    }
                }
                finally { NetNode.ReleaseConsumedList(teleports); }
            }
            if (_heldBossHeroTeleport is not { } held)
                return;

            if (held.Source != net || held.World != net.BossPlacementWorld || net.RestartPending)
            {
                _heldBossHeroTeleport = null;
                return;
            }
            if (string.IsNullOrWhiteSpace(levelId))
                return;
            var arena = levelId.Trim();
            if (!BossLevelIds.Contains(arena) ||
                (held.Arena.Length != 0 && !string.Equals(held.Arena, arena, StringComparison.OrdinalIgnoreCase)))
            {
                _heldBossHeroTeleport = null;
                return;
            }
            if (held.Arena.Length == 0)
                _heldBossHeroTeleport = (net, world, arena, held.Placement);

            // A boss intro can already own the hero, so do not require free control.
            var localHero = me;
            if (localHero == null || localHero.destroyed || localHero.life <= 0 ||
                IsLocalPlayerDowned() || localHero._level is not { destroyed: false, map: not null })
                return;
            var currentLevelId = GetCurrentLevelId();
            if (!string.Equals(currentLevelId, arena, StringComparison.OrdinalIgnoreCase))
                return;
            if (HasAppliedBossHeroTeleport(currentLevelId))
            {
                _heldBossHeroTeleport = null;
                return;
            }

            var teleport = held.Placement;
            SuppressBossCineSend(currentLevelId);
            _suppressBossTriggerNetSendUntilTick =
                Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossHeroTeleportEchoSuppressSeconds);
            localHero.cancelVelocities();
            localHero.setPosPixel(teleport.X, teleport.Y - BossHeroTeleportYOffsetPx);
            _heldBossHeroTeleport = null;
            MarkBossHeroTeleportApplied(currentLevelId);
            net.MarkPositionTeleport();
            localHero.dir = teleport.Dir;
        }

        private bool TrySyncBossCinematicFromLocalTrigger(
            string levelId,
            string? genericEventId)
        {
            if (string.IsNullOrWhiteSpace(levelId) || !BossLevelIds.Contains(levelId))
                return false;

            var game = dc.pr.Game.Class.ME;
            var hero = game?.hero ?? me;
            var level = hero?._level;
            if (game == null || hero == null || level == null)
                return false;

            var currentCine = game.curCine;
            if (currentCine != null && !currentCine.destroyed)
                return IsBossIntroCinematic(currentCine);

            if (GameHasAnyCinematic(game))
                return false;

            if (!DidBossHiddenTriggerStart(level, genericEventId))
                return false;

            _lastBossCineSentLevelId = levelId;
            _lastBossCineSentTick = Stopwatch.GetTimestamp();
            return true;
        }

        private static bool DidBossHiddenTriggerStart(Level level, string? genericEventId)
        {
            if (level == null || string.IsNullOrWhiteSpace(genericEventId))
                return false;

            var entitiesByClass = level.entitiesByClass;
            var triggerClid = HiddenTrigger.Class.__clid;
            var entries = entitiesByClass?.get(triggerClid) as dc.hl.types.ArrayObj;
            if (entries == null)
                return false;

            for (var i = 0; i < entries.length; i++)
            {
                if (entries.getDyn(i) is not HiddenTrigger ht)
                    continue;

                var evId = ht.genericEventId?.ToString();
                if (!string.Equals(evId, genericEventId, StringComparison.Ordinal))
                    continue;

                if (ht.used)
                    return true;
            }

            return false;
        }

        private bool TryTriggerBossCinematic(
            string levelId,
            string? genericEventId,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(levelId))
                    return false;

                if (!BossLevelIds.Contains(levelId))
                    return false;

                var game = dc.pr.Game.Class.ME;
                var hero = game?.hero ?? me;
                var level = hero?._level;
                if (game == null || level == null || hero == null)
                    return false;

                var currentCine = game.curCine;
                if (currentCine != null && !currentCine.destroyed)
                    return IsBossIntroCinematic(currentCine);

                var entitiesByClass = level.entitiesByClass;
                if (entitiesByClass != null)
                {
                    var triggerClid = HiddenTrigger.Class.__clid;
                    var entries = entitiesByClass.get(triggerClid) as dc.hl.types.ArrayObj;
                    if (entries != null)
                    {
                        // Without an event id the host position is the only room identity.
                        // A used trigger or one in a different Boss Rush room cannot stand in.
                        bool anonymous = string.IsNullOrWhiteSpace(genericEventId);
                        nint room = 0;
                        if (anonymous)
                        {
                            if (snapX is not double x || snapY is not double y || !double.IsFinite(x) || !double.IsFinite(y))
                                return false;
                            room = level.map?.getRoomAt((int)System.Math.Floor(x / 24), (int)System.Math.Floor(y / 24))?.HashlinkPointer ?? 0;
                            if (room == 0) return false;
                        }
                        HiddenTrigger? usedReplayCandidate = null;
                        for (var i = 0; i < entries.length; i++)
                        {
                            if (entries.getDyn(i) is not HiddenTrigger ht)
                                continue;

                            var evId = ht.genericEventId?.ToString();
                            if (string.IsNullOrEmpty(evId))
                                continue;
                            if (!anonymous)
                            {
                                if (!string.Equals(evId, genericEventId, StringComparison.Ordinal))
                                    continue;
                            }
                            else if (ht.used || !BossRoomGenericEventIds.Contains(evId) ||
                                level.map?.getRoomAt(ht.cx, ht.cy)?.HashlinkPointer != room)
                            {
                                continue;
                            }

                            if (ht.used)
                            {
                                usedReplayCandidate ??= ht;
                                continue;
                            }

                            if (GameHasAnyCinematic(game))
                                return false;

                            TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                            RunWithSuppressedBossCineSend(() => ht.trigger(hero));
                            if (DidBossTriggerStart(game, ht))
                            {
                                TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                                _lastBossCineSentLevelId = levelId;
                                _lastBossCineSentTick = Stopwatch.GetTimestamp();
                                return true;
                            }

                            return false;
                        }

                        if (usedReplayCandidate != null && TryReplayBossHiddenTrigger(usedReplayCandidate, hero, snapX, snapY, snapDir, finalX, finalY, finalDir))
                        {
                            _lastBossCineSentLevelId = levelId;
                            _lastBossCineSentTick = Stopwatch.GetTimestamp();
                            return true;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(genericEventId) &&
                    TryCreateBossCinematicDirectly(level, hero, genericEventId, snapX, snapY, snapDir, finalX, finalY, finalDir))
                {
                    MarkBossRoomHiddenTriggersUsed(level, genericEventId);
                    _lastBossCineSentLevelId = levelId;
                    _lastBossCineSentTick = Stopwatch.GetTimestamp();
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private bool TryReplayBossHiddenTrigger(
            HiddenTrigger trigger,
            Hero hero,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            if (trigger == null || hero == null)
                return false;

            try
            {
                var wasUsed = trigger.used;
                var game = dc.pr.Game.Class.ME;
                if (GameHasAnyCinematic(game))
                    return false;

                try
                {
                    trigger.used = false;
                    TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                    RunWithSuppressedBossCineSend(() => trigger.trigger(hero));
                    if (!DidBossTriggerStart(game, trigger)) return false;
                    TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                    return true;
                }
                finally { trigger.used = wasUsed; }
            }
            catch
            {
                return false;
            }
        }

        private static bool DidBossTriggerStart(dc.pr.Game? game, HiddenTrigger trigger)
        {
            if (trigger != null)
            {
                try
                {
                    if (trigger.used)
                        return true;
                }
                catch
                {
                }
            }

            var currentCine = game?.curCine;
            return currentCine != null && !currentCine.destroyed && IsBossIntroCinematic(currentCine);
        }

        private static bool GameHasAnyCinematic(dc.pr.Game? game)
        {
            if (game == null)
                return false;

            try
            {
                return game.hasCinematic();
            }
            catch
            {
                var currentCine = game.curCine;
                return currentCine != null && !currentCine.destroyed;
            }
        }

        private void TrySnapHeroToBossCinePosition(Hero hero, double? snapX, double? snapY, int? snapDir)
        {
            if (hero == null || !snapX.HasValue || !snapY.HasValue)
                return;

            try { hero.cancelVelocities(); } catch { }
            SnapHeroToDownedPosition(hero, snapX.Value, snapY.Value, clampToGround: false);
            if (snapDir.HasValue)
            {
                try { hero.dir = snapDir.Value; } catch { }
            }
        }

        private static bool IsBossIntroCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;

            try
            {
                // EnterDookuBossRoom only starts Dracula's scene. The scene itself is one of the EDBR_* classes.
                if (cine is EnterDookuBRCineBase)
                    return true;
                var typeName = cine.GetType().Name ?? string.Empty;
                return BossIntroCineTypeNames.Contains(typeName);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsBossPhaseTransitionCinematic(dc.GameCinematic? cine)
        {
            if (cine == null)
                return false;

            try
            {
                return BossPhaseTransitionCineTypeNames.Contains(cine.GetType().Name ?? string.Empty);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Intro OR mid-fight transformation: cines during which the local cine script owns the boss.</summary>
        private static bool IsBossOwnedCinematic(dc.GameCinematic? cine)
            => IsBossIntroCinematic(cine) || IsBossPhaseTransitionCinematic(cine);

        private bool TryCreateBossCinematicDirectly(
            Level level,
            Hero hero,
            string genericEventId,
            double? snapX,
            double? snapY,
            int? snapDir,
            double? finalX,
            double? finalY,
            int? finalDir)
        {
            if (level == null || hero == null || string.IsNullOrWhiteSpace(genericEventId))
                return false;

            try
            {
                TrySnapHeroToBossCinePosition(hero, snapX, snapY, snapDir);
                switch (genericEventId.Trim())
                {
                    case "roomDeath":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomDeathBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomBeholder":
                    case "roomBerserk":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomCollectorBoss":
                        RunWithSuppressedBossCineSend(() => RunWithHostCounter(level.game?.user, "collectorMet", StoryOf(level).CollectorMet, () =>
                        {
                            if (level.game?.user?.story?.counters is { } counters &&
                                CoopAdvancedHardening.ReadStoryCounter(counters, "collectorMet") == 1)
                                _ = new StartCollectorFightAlt(hero);
                            else
                                _ = new MeetCollectorEnd(null);
                        }));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomDooku":
                        RunWithSuppressedBossCineSend(() => _ = new EnterDookuBossRoom(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomGardenerBoss":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomGardenerBoss(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomGiant":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.boss is Giant giant)
                            {
                                var modifiers = giant.bossRushModifiers;
                                if (modifiers != null && modifiers.enabled)
                                {
                                    _ = new EnterModifiedGiantRoom(hero);
                                    return;
                                }
                            }

                            _ = new EnterGiantRoom(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomKingsHand":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.game.isBossRush())
                            {
                                _ = new EnterThroneBossRush(hero);
                                return;
                            }

                            if (hero.hasSkin("king".AsHaxeString(), null))
                                return;

                            _ = new EnterThroneRoom(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomKingsHandAsKing":
                        if (!hero.hasSkin("king".AsHaxeString(), null))
                            return false;

                        RunWithSuppressedBossCineSend(() => _ = new EnterThroneRoomAsKing(hero));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomMamaTick":
                        RunWithSuppressedBossCineSend(() => RunWithHostTickPriest(level.game?.user, StoryOf(level).TickPriestMet, () =>
                        {
                            var storyProgress = 0;
                            try
                            {
                                var ug = level.game?.user;
                                if (ug != null)
                                {
                                    var sp = ug.story.getNpcProgress(new NpcId.TickPriest());
                                    storyProgress = sp ?? 0;
                                }
                            }
                            catch { }

                            if (storyProgress > 0 && level.boss is MamaTick mamaTick)
                            {
                                mamaTick.publicEmerge();
                                return;
                            }

                            _ = new EnterRoomBoss(hero);
                        }));
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomQueen":
                        RunWithSuppressedBossCineSend(() => _ = new EnterRoomQueenBoss());
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;

                    case "roomBehemoth":
                        RunWithSuppressedBossCineSend(() =>
                        {
                            if (level.boss is Behemoth behemoth)
                            {
                                var modifiers = behemoth.bossRushModifiers;
                                if (modifiers != null && modifiers.bossRushClone != null)
                                {
                                    _ = new EnterDualBehemoth(hero);
                                    return;
                                }
                            }

                            _ = new EnterRoomBoss(hero);
                        });
                        TrySnapHeroToBossCinePosition(hero, finalX, finalY, finalDir);
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static void MarkBossRoomHiddenTriggersUsed(Level level, string genericEventId)
        {
            if (level == null || string.IsNullOrWhiteSpace(genericEventId))
                return;

            try
            {
                var entries = level.entitiesByClass?.get(HiddenTrigger.Class.__clid) as dc.hl.types.ArrayObj;
                if (entries == null)
                    return;

                for (var i = 0; i < entries.length; i++)
                {
                    if (entries.getDyn(i) is not HiddenTrigger ht)
                        continue;

                    var eventId = ht.genericEventId?.ToString();
                    if (!string.Equals(eventId, genericEventId, StringComparison.Ordinal))
                        continue;

                    ht.used = true;
                }
            }
            catch
            {
            }
        }

        private bool IsBossCineSendSuppressed(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            var normalized = levelId.Trim();
            if (normalized.Length == 0)
                return false;

            if (!_suppressBossCineEchoByLevel.TryGetValue(normalized, out var expiry))
                return false;

            var now = Stopwatch.GetTimestamp();
            if (now < expiry)
                return true;

            _suppressBossCineEchoByLevel.Remove(normalized);
            return false;
        }

        private void SuppressBossCineSend(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            var normalized = levelId.Trim();
            if (normalized.Length == 0)
                return;

            _suppressBossCineEchoByLevel[normalized] =
                Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * BossCineEchoSuppressSeconds);
        }

        private bool IsBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            return _completedBossCineLevels.Contains(levelId.Trim());
        }

        private void MarkBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _completedBossCineLevels.Add(levelId.Trim());
        }

        private void ClearBossCineCompleted(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _completedBossCineLevels.Remove(levelId.Trim());
        }

        private void RunWithSuppressedBossCineSend(Action action)
        {
            if (action == null)
                return;

            _suppressBossCineSendDepth++;
            try
            {
                action();
            }
            finally
            {
                _suppressBossCineSendDepth--;
            }
        }

        private bool HasAppliedBossHeroTeleport(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            return _appliedBossHeroTeleportLevels.Contains(levelId.Trim());
        }

        private void MarkBossHeroTeleportApplied(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            _appliedBossHeroTeleportLevels.Add(levelId.Trim());
        }

        private void SuppressRemoteBossDeathCineIfNeeded()
        {
            if (_netRole != NetRole.Client || _net == null || !_net.IsAlive)
                return;

            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                if (cine == null || cine.destroyed)
                    return;

                if (cine is DeadBase || cine is RemoteDownedCorpse)
                    return;

                var typeName = cine.GetType().Name ?? string.Empty;
                if (!BossDeathCineTypeNames.Contains(typeName))
                    return;

                SuppressRemoteBossDeathCineState(cine);
            }
            catch
            {
            }
        }

        private bool ShouldSuppressRemoteBossDeathCineConstruction()
        {
            return _netRole == NetRole.Client && _net != null && _net.IsAlive;
        }

        private void SuppressRemoteBossDeathCineState(dc.GameCinematic? cine)
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                if (game != null && cine != null && ReferenceEquals(game.curCine, cine))
                    game.curCine = null;
            }
            catch
            {
            }

            try { cine?.destroy(); } catch { }
            try { cine?.disposeImmediately(); } catch { }
            try { me?.cancelSkillControlLock(); } catch { }
            try { me?.unlockControls(); } catch { }
            EnsureHeroVisibilityAfterRoomChange(me);
        }

        /// <summary>
        /// True while a boss-intro cinematic (letterbox room entrance) is running locally. The
        /// mob sync layer consults this to leave the boss alone while the cine script owns it.
        /// </summary>
        internal static bool IsLocalBossIntroCineActive()
        {
            try
            {
                var game = dc.pr.Game.Class.ME;
                var cine = game?.curCine;
                return cine != null && !cine.destroyed && IsBossOwnedCinematic(cine);
            }
            catch
            {
                return false;
            }
        }

        private dc.GameCinematic? _watchedBossIntroCine;
        private long _watchedBossIntroCineStartTick;
        private double _watchedBossIntroActiveSeconds;
        private double _nextBossIntroSampleSeconds;
        private (int Steps, double Clock) _watchedBossIntroQueue;
        private dc.en.mob.Boss? _watchedBossIntroBoss;
        private const double BossIntroCineStallSeconds = 30.0;
        private const double BossIntroCineSampleSeconds = 0.5;
        private const double BossIntroCineMaxFrameSeconds = 1.0;

        /// <summary>
        /// Control-unlock guarantee: no boss-intro cinematic may hold the letterbox and the
        /// hero's controls for good. A scene that makes no progress for 30 s (desynced boss
        /// state, broken script condition) is ended. How long it lasts in all does not matter:
        /// the Giant's speech waits for the player's button seven times.
        /// </summary>
        private void EnforceBossIntroCineControlUnlock()
        {
            try
            {
                var game = _netRole != NetRole.None && _net is { IsAlive: true } ? dc.pr.Game.Class.ME : null;
                var cine = game?.curCine;
                var isIntro = cine != null && !cine.destroyed && IsBossOwnedCinematic(cine);
                TrackHostBossIntro(isIntro && IsBossIntroCinematic(cine));
                if (!isIntro)
                {
                    _watchedBossIntroBoss = null;
                    _watchedBossIntroCine = null;
                    _watchedBossIntroCineStartTick = 0;
                    return;
                }

                // Accumulate only unpaused intervals. A pause can outlast the entire cap.
                if (!ReferenceEquals(_watchedBossIntroCine, cine))
                {
                    _watchedBossIntroCine = cine;
                    _watchedBossIntroActiveSeconds = 0;
                    _watchedBossIntroCineStartTick = 0;
                    _nextBossIntroSampleSeconds = 0;
                    _watchedBossIntroQueue = default;
                    // A phase change (FakeKillDooku) replaces its boss itself.
                    _watchedBossIntroBoss = (IsBossIntroCinematic(cine) || cine is FakeHeroDeath) && me?._level?.boss is { destroyed: false, life: > 0 } boss ? boss : null;
                }
                if (game!.paused)
                {
                    _watchedBossIntroCineStartTick = 0;
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                // The scene stood still during a long frame as well, so such a frame proves no stall.
                if (_watchedBossIntroCineStartTick != 0)
                    _watchedBossIntroActiveSeconds += System.Math.Min(BossIntroCineMaxFrameSeconds,
                        Stopwatch.GetElapsedTime(_watchedBossIntroCineStartTick, now).TotalSeconds);
                _watchedBossIntroCineStartTick = now;
                if (_watchedBossIntroActiveSeconds < _nextBossIntroSampleSeconds)
                    return;
                // The partner may win while this player still reads. The next steps would then act on a dead boss. The
                // Giant dies only at the end of the host's GiantDeath, so his intro can run on until then.
                var bossDied = _watchedBossIntroBoss is { } watched && (watched.destroyed || watched.life <= 0);
                if (!bossDied)
                {
                    if (BossIntroAdvanced(cine!))
                        _watchedBossIntroActiveSeconds = 0;
                    _nextBossIntroSampleSeconds = _watchedBossIntroActiveSeconds + BossIntroCineSampleSeconds;
                    if (_watchedBossIntroActiveSeconds < BossIntroCineStallSeconds)
                        return;
                }

                _watchedBossIntroBoss = null;
                _watchedBossIntroCine = null;
                _watchedBossIntroCineStartTick = 0;
                if (bossDied || !FinishBossIntroNatively(cine!))
                {
                    SuppressRemoteBossDeathCineState(cine);
                    RestoreViewportToLocalHero();
                    if (!bossDied)
                        ReadyBossWithoutIntro();
                }
                if (bossDied)
                    return;
                MultiplayerUI.PushSystemMessage(LobbySession.PairText(
                    "Boss intro stalled. Skipping it.",
                    "Вступление босса зависло. Пропускаем его."), 4.0, 1.0);
            }
            catch
            {
            }
        }

        /// <summary>
        /// A scene plays on while a step leaves its queue, the timer of a step runs, or a spoken line waits for the
        /// player: the game waits for his button as long as he reads (GameCinematic.update sends "next", which also
        /// ends a wait for ""). Any other signal that never comes is a stall.
        /// </summary>
        private bool BossIntroAdvanced(dc.GameCinematic cine)
        {
            try
            {
                var queues = cine.cm.queues;
                var steps = 0;
                var clock = 0.0;
                var reading = false;
                for (var i = 0; i < queues.length; i++)
                {
                    if (queues.getDyn(i) is not dc.hl.types.ArrayObj queue || queue.length == 0)
                        continue;
                    steps += queue.length;
                    if (queue.getDyn(0) is not virtual_f_s_t_ step)
                        continue;
                    var signal = step.s?.ToString();
                    if (signal == null)
                        clock += step.t;
                    else if (signal is "" or "next")
                        reading = true;
                }

                // Without a controller GameCinematic.update reads no button.
                var advanced = _watchedBossIntroQueue != (steps, clock) ||
                    (reading && dc.pr.Game.Class.ME?.controller != null);
                _watchedBossIntroQueue = (steps, clock);
                return advanced;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Ends a stalled intro the way the game ends it: boss ready, arena shut, boss bar, music and camera. A scene
        /// that is only destroyed leaves a boss nobody can damage in an arena nobody can leave.
        /// </summary>
        private static bool FinishBossIntroNatively(dc.GameCinematic cine)
        {
            try
            {
                if (cine.onExit()) // runs onSkip and marks the scene destroyed; false without a skip
                    return true;
                // Most intros have no skip. Their remaining steps lead to the same end, but they need the boss.
                if (me?._level?.boss is not { destroyed: false })
                    return false;
                cine.cm.skip();
                return cine.destroyed;
            }
            catch
            {
                return false;
            }
        }

        private static void ReadyBossWithoutIntro()
        {
            try
            {
                if (me?._level?.boss is { destroyed: false, life: > 0 } boss && !boss.isReady())
                {
                    boss.unlockAi();
                    boss.setReady();
                }
            }
            catch
            {
            }
        }

        // BOSSCINE events of the host's own scenes. No native trigger has such an id.
        private const string RunEndingCineEventId = "@run-ending"; // ends the run, both players go on to the next one
        private const string StoryEndingCineEventId = "@story-ending"; // ends the run on the host's title screen
        private const string ClockTowerCineEventId = "@clock-tower"; // GotoClockTower moves the host to the Clock Room
        private const string HostBossIntroEventId = "@boss-intro", HostBossIntroEndEventId = "@boss-intro-end";
        private const string HostSaveHeldEventId = "@save-held"; // answers the guest's Save & Quit while the host is in a scene
        private static readonly HashSet<string> RunEndingCineTypeNames = new(StringComparer.Ordinal)
        {
            "KillKingCinem", "KillQueenCinem", "KillDookuBeastCinem", "EndCollectorPreSmash",
            "EnterTimeKeeperRoomFirst", "HomunculusFountainExit", "LighthousePipeExit"
        };
        private const double RunEndingNoticeSeconds = 12.0;
        private long _hostRunEndingNoticeTick;

        private dc.pr.Game? _endingWorld; // an ending has begun in this world
        private string? _endingCineEventId;

        /// <summary>
        /// The ending of this run still plays. It saves the finished run and launches the next one (or opens the title) by
        /// itself. Its scenes follow one another at once, but for popups that take the controls (the Collector's reward, the
        /// speedrun table) and the way of the head to the fountain after the King. The title fades in after the run has been
        /// ended (User.endMainGame). An ending can also break off. Then none of this is left, and nobody may wait for it.
        /// </summary>
        internal static bool RunIsEnding(dc.pr.Game? game)
        {
            if (game == null)
                return false;
            try
            {
                if (game.curCine is Credits)
                    return true;
                if (Instance?._endingWorld is not { } ending || ending.HashlinkPointer != game.HashlinkPointer)
                    return false;
                return GameHasAnyCinematic(game) || game.controller?.parent?.exclusiveId != null ||
                    game.user is { mainGame: null } || !IsLocalPlayerDowned() && HeadIsOut(game.curLevel);
            }
            catch { return false; }
        }

        private static bool HeadIsOut(Level? level)
        {
            if (level?.entitiesByClass?.get(HomunculusEntityClassId) is not dc.hl.types.ArrayObj heads)
                return false;
            for (var i = 0; i < heads.length; i++)
                if (heads.getDyn(i) is dc.en.Homunculus { destroyed: false })
                    return true;
            return false;
        }

        internal static void EndingIsOver()
        {
            if (Instance is { } mod) mod._endingWorld = null;
        }

        /// <summary>The guest asked for a Restart while the ending plays. He reads again why nothing happens.</summary>
        internal static void TellGuestRunIsEnding()
        {
            if (Instance is { } mod) mod.SendHostScene(mod._endingCineEventId ?? RunEndingCineEventId);
        }

        /// <summary>The host is in a scene, so the guest's Save and Quit cannot save now.</summary>
        internal static void TellGuestSaveIsHeld() => Instance?.SendHostScene(HostSaveHeldEventId);

        private void SendHostScene(string eventId)
        {
            if (_netRole != NetRole.Host || _net is not { IsAlive: true } net)
                return;
            // Can run inside a native scene constructor: a send error must not end the host's scene.
            try { net.SendBossCine($"{(string.IsNullOrWhiteSpace(levelId) ? "-" : levelId.Trim())}|{eventId}"); } catch { }
        }

        /// <summary>The guest sees none of these scenes. Without a word his partner just stops moving for minutes.</summary>
        private void AnnounceHostScene(dc.GameCinematic? cine)
        {
            if (_netRole != NetRole.Host || cine == null)
                return;
            if (cine is GotoClockTower)
                SendHostScene(ClockTowerCineEventId);
            else if (RunEndingCineTypeNames.Contains(cine.GetType().Name))
            {
                // Boss Rush, Training and Daily have no main game. No next run follows there.
                _endingWorld = dc.pr.Game.Class.ME is { user.mainGame: not null } game ? game : null;
                _endingCineEventId = cine is EndCollectorPreSmash && HostWearsKingOutfit() ? StoryEndingCineEventId : RunEndingCineEventId;
                SendHostScene(_endingCineEventId);
            }
        }

        // Collector.hx:1601: in this outfit the last scene is DoubleHero, whose credits end on the title screen.
        private static bool HostWearsKingOutfit()
        {
            try { return (dc.pr.Game.Class.ME?.hero ?? me)?.hasSkin("king".AsHaxeString(), null) == true; }
            catch { return false; }
        }

        private void ReceiveHostScene(NetNode net, string hostLevelId, string eventId)
        {
            if (eventId.StartsWith("@servants-", StringComparison.Ordinal))
            {
                Servants.ServantProgress(net, hostLevelId, eventId);
                return;
            }
            switch (eventId)
            {
                case RunEndingCineEventId:
                case StoryEndingCineEventId:
                    net.PauseRequestDeadline = 0;
                    _hostRunEndingNoticeTick = Stopwatch.GetTimestamp();
                    MultiplayerUI.PushSystemMessage(eventId == StoryEndingCineEventId
                        ? LobbySession.PairText(
                            "The host is watching the last scene of the story. After it you both return to the menu.",
                            "Хост смотрит последнюю сцену истории. После неё вы оба вернётесь в меню.")
                        : LobbySession.PairText(
                            "The host is watching a story scene that ends this run. You will go on together.",
                            "Хост смотрит сюжетную сцену, которая завершает этот забег. Дальше вы пойдёте вместе."),
                        RunEndingNoticeSeconds, 1.0);
                    break;
                case ClockTowerCineEventId:
                    _followToClockTower = net;
                    break;
                case HostBossIntroEventId:
                    _hostBossIntroLevel = hostLevelId;
                    _hostBossIntroNoticeDue = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * HostBossIntroGraceSeconds);
                    break;
                case HostBossIntroEndEventId:
                    _hostBossIntroLevel = null;
                    break;
                case HostSaveHeldEventId:
                    TwinCells.Modes.SharedLoot.SharedLootRun.DepartureHeld();
                    break;
            }
        }

        /// <summary>
        /// Everything heard or announced about the scenes of a world that has ended. The next one can start on the same level,
        /// and there it would hold back the boss scene, repeat a notice for ever or send the guest to the Clock Room.
        /// </summary>
        private void ForgetBossScenes()
        {
            _pendingBossCineApplyByLevel.Clear();
            _suppressBossCineEchoByLevel.Clear();
            _completedBossCineLevels.Clear();
            _appliedBossHeroTeleportLevels.Clear();
            _heldBossHeroTeleport = null;
            _lastBossCineSentLevelId = null;
            _lastBossCineSentTick = 0;
            _hostBossIntroLevel = null;
            _bossIntroAnnounced = false;
            _followToClockTower = null;
            _hostRunEndingNoticeTick = 0;
        }

        private bool _cutIntroDue;

        private const int Untouchable = 5; // Entity.canBeHit is false while it lasts. A boss has it from his first moment on

        /// <summary>
        /// An older build could save the world in the middle of a boss scene of the host (SharedLootRun.HoldForScene). The trigger
        /// of that scene is used up and its boss never gets ready, so nobody can hurt him and the arena stays shut. Both PCs have
        /// loaded this world, and each plays its scene again.
        /// </summary>
        private void ReplayCutBossIntro(dc.pr.Game game, Hero hero)
        {
            HiddenTrigger? trigger = null;
            try
            {
                if (hero._level is not { } level || TwinCells.Pairs.PairNativeIO.RestoredCheckpoint(level) == null)
                {
                    _cutIntroDue = false;
                    return;
                }
                if (GameHasAnyCinematic(game))
                    return;
                _cutIntroDue = false;
                if (FindCutBossScene(level) is not { } cut)
                    return;

                var eventId = cut.genericEventId.ToString();
                if (_netRole == NetRole.Client && _net != null &&
                    Servants.HoldServantIntro(_net, cut, eventId, out bool waiting))
                {
                    _cutIntroDue = waiting;
                    return;
                }
                if (eventId == "roomDooku" && level.boss is not Dooku)
                {
                    // Dracula has already turned into the beast. The first scene would act on the wrong boss, and the second one
                    // has no trigger and leaves the heroes in the wrong hall.
                    Logger.Warning("[NetMod] This save was made while Dracula turned into the beast. The fight cannot go on");
                    MultiplayerUI.PushSystemMessage(LobbySession.PairText(
                        "This save was made inside a boss scene, and that fight cannot go on. Please start a new run.",
                        "Сохранение сделано внутри сцены с боссом, и этот бой не продолжить. Начните новый забег."), 12.0, 1.5);
                    return;
                }

                Logger.Warning("[NetMod] This save was made inside a boss scene. The scene can start again event={Event}", eventId);
                trigger = cut;
                trigger.used = false;
                // A player outside the room of these fights walks into the zone, as on the first visit. The other scenes bring him in.
                if (!BossRoomGenericEventIds.Contains(eventId) && !InSameRoom(level, trigger, hero))
                    return;
                if (eventId == "roomCollectorBoss")
                    // The counter changes at the beginning of the first meeting, and the Collector's NPC goes at its end. While he
                    // still stands there, it is that scene which was cut.
                    RunWithHostCounter(game.user, "collectorMet",
                        FindEntity<dc.en.inter.npc.Collector>(level, CutSceneIndex.CollectorNpc) == null, () => cut.trigger(hero));
                else
                    trigger.trigger(hero);
            }
            catch (Exception ex)
            {
                _cutIntroDue = false;
                if (trigger != null) trigger.used = true; // or the zone would try the same in every frame
                Logger.Warning(ex, "[NetMod] The boss scene of this save could not start again");
            }
        }

        // The used trigger of a boss scene whose end this world has not seen.
        private static HiddenTrigger? FindCutBossScene(Level level)
        {
            if (level.entitiesByClass?.get(CutSceneIndex.HiddenTrigger) is not dc.hl.types.ArrayObj triggers)
                return null;
            for (var i = 0; i < triggers.length; i++)
                if (triggers.getDyn(i) is HiddenTrigger { used: true } trigger && BossStillWaits(level, trigger))
                    return trigger;
            return null;
        }

        private static bool BossStillWaits(Level level, HiddenTrigger trigger)
        {
            var eventId = trigger.genericEventId?.ToString();
            switch (eventId)
            {
                case null:
                    return false;
                case "roomMedusa": // her room is part of a larger level, and native code looks her up in the same way
                    return FindEntity<Medusa>(level, CutSceneIndex.Medusa, trigger) is { life: > 0 } medusa && !medusa.isReady();
                // The Servants are no bosses of their own. Each scene brings in one more of them. She lets go of the arena when she
                // has lost her first fight, and until then she is only out of reach before the end of that scene.
                case "startAmazonSurvivalBossFight":
                    return ServantStillWaits(FindEntity<AmazonSurvival>(level, CutSceneIndex.AmazonSurvival));
                case "startAmazonTacticBossFight":
                    return ServantStillWaits(FindEntity<AmazonTactic>(level, CutSceneIndex.AmazonTactic));
                case "startAmazonBrutalBossFight":
                    return ServantStillWaits(FindEntity<AmazonBrutal>(level, CutSceneIndex.AmazonBrutal));
                default:
                    // To a hero who knows the Tick Priest, Mama Tick only shows herself, without a scene. Such a world is saved
                    // natively, and she gets ready at the first hit.
                    return BossRoomGenericEventIds.Contains(eventId) && level.boss is { destroyed: false, life: > 0 } boss &&
                        !boss.isReady() && (boss is not MamaTick || boss.hasAffect(Untouchable));
            }
        }

        private static bool ServantStillWaits(AmazonBase? servant) =>
            servant is { life: > 0, didTriggerDoor: false } && !servant.get_inBossFight() && servant.hasAffect(Untouchable);

        private static T? FindEntity<T>(Level level, int clid, Entity? roomOf = null) where T : Entity
        {
            if (level.entitiesByClass?.get(clid) is not dc.hl.types.ArrayObj entities)
                return null;
            for (var i = 0; i < entities.length; i++)
                if (entities.getDyn(i) is T { destroyed: false } entity && (roomOf == null || InSameRoom(level, roomOf, entity)))
                    return entity;
            return null;
        }

        private static bool InSameRoom(Level level, Entity one, Entity other) =>
            level.map?.getRoomAt(one.cx, one.cy) is { } room &&
            level.map.getRoomAt(other.cx, other.cy)?.HashlinkPointer == room.HashlinkPointer;

        private bool _bossIntroAnnounced;
        private string? _hostBossIntroLevel;
        private long _hostBossIntroNoticeDue;
        private const double HostBossIntroGraceSeconds = 4.0;
        private const double HostBossIntroNoticeSeconds = 15.0;

        /// <summary>
        /// The host's boss does nothing and takes no damage until the host's own scene ends, and he may read as long as he
        /// likes. A guest who has skipped the scene is told why he stands before a motionless boss.
        /// </summary>
        private void TrackHostBossIntro(bool localIntro)
        {
            if (_netRole == NetRole.Host)
            {
                if (localIntro == _bossIntroAnnounced)
                    return;
                _bossIntroAnnounced = localIntro;
                SendHostScene(localIntro ? HostBossIntroEventId : HostBossIntroEndEventId);
                return;
            }

            _bossIntroAnnounced = false;
            if (_hostBossIntroLevel == null)
                return;
            if (_net is not { IsAlive: true })
            {
                _hostBossIntroLevel = null;
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (localIntro)
                _hostBossIntroNoticeDue = now + (long)(Stopwatch.Frequency * HostBossIntroGraceSeconds);
            if (now < _hostBossIntroNoticeDue || !string.Equals(levelId?.Trim(), _hostBossIntroLevel, StringComparison.OrdinalIgnoreCase))
                return;
            _hostBossIntroNoticeDue = now + (long)(Stopwatch.Frequency * HostBossIntroNoticeSeconds);
            MultiplayerUI.PushSystemMessage(LobbySession.PairText(
                "The host is still in the boss scene. The fight starts when it ends.",
                "Хост ещё смотрит сцену с боссом. Бой начнётся, когда она закончится."), 6.0, 1.0);
        }

        private NetNode? _followToClockTower;

        /// <summary>
        /// In the run after the first Collector kill a glitch in the Prisoners' Quarters takes the host to the Clock Room.
        /// It is no door, so no exit commit follows, and a guest leaves a level only by one. He takes the same way here: the
        /// level load waits for the host's seed and graph as at every door.
        /// </summary>
        private void FollowHostToClockTower(NetNode net)
        {
            if (_followToClockTower == null)
                return;
            if (_followToClockTower != net || net.RestartPending ||
                string.Equals(levelId?.Trim(), "TopClockTower", StringComparison.OrdinalIgnoreCase))
            {
                _followToClockTower = null;
                return;
            }

            var game = dc.pr.Game.Class.ME;
            var hero = me;
            if (game == null || hero == null || hero.destroyed || hero._level is not { destroyed: false })
                return;
            var downed = IsLocalPlayerDowned();
            // His own downed scene lasts until somebody revives him, and the host has left.
            if (downed ? game.curCine is LevelTransition : hero.life <= 0 || GameHasAnyCinematic(game))
                return;

            _followToClockTower = null;
            Logger.Information("[NetMod] Following the host's glitch to the Clock Room downed={Downed}", downed);
            try
            {
                if (!downed)
                {
                    _ = new GotoClockTower(hero);
                    return;
                }
                if (TwinCells.Difficulty.CoopDifficultyHooks.Session.RunMode == TwinCells.Difficulty.CoopDifficultyRules.Ordinary)
                    ApplyLocalDownedExitPenaltyIfNeeded();
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "[NetMod] The glitch scene failed. Leaving without it");
            }
            // As at a door the downed player goes through: no scene of his own, only the level change.
            DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
            PrepareRemoteKingsForLevelTransition("clock-tower");
            _ = LevelTransition.Class.gotoNoLoading("TopClockTower".AsHaxeString());
        }

        /// <summary>
        /// Only the host's world can end the run. The same step on a guest ends his copy alone, and he drops out of the session.
        /// </summary>
        internal bool RefuseGuestRunEnd()
        {
            if (!ShouldSuppressRemoteBossDeathCineConstruction())
                return false;
            if (_hostRunEndingNoticeTick == 0 ||
                Stopwatch.GetElapsedTime(_hostRunEndingNoticeTick).TotalSeconds >= RunEndingNoticeSeconds)
                MultiplayerUI.PushSystemMessage(LobbySession.PairText(
                    "Only the host can end this run. Wait for the host.",
                    "Завершить этот забег может только хост. Дождитесь его."), 6.0, 1.0);
            return true;
        }

        private void Hook_Throne_onActivate(Hook_Throne.orig_onActivate orig, Throne self, Hero hero, bool longPress)
        {
            // Native code disables the throne first. The guest's ending never plays, so it would stay dead.
            if (!RefuseGuestRunEnd())
                orig(self, hero, longPress);
        }

        // Refused here and not at the drain: with five Boss Cells native code only says there that the drain is blocked.
        // Nothing else uses the scene object. The hero's controls stay as they are, because his head is still out.
        private void Hook__HomunculusFountainExit__constructor__(Hook__HomunculusFountainExit.orig___constructor__ orig, HomunculusFountainExit e)
        {
            if (RefuseGuestRunEnd())
                return;
            orig(e);
            AnnounceHostScene(e);
        }

        private void Hook__LighthousePipeExit__constructor__(Hook__LighthousePipeExit.orig___constructor__ orig, LighthousePipeExit e)
        {
            if (RefuseGuestRunEnd())
                return;
            orig(e);
            AnnounceHostScene(e);
        }

        /// <summary>
        /// HiddenTrigger.trigger picks four scenes from the local save: the Time Keeper's kick-back (roomBerserk), the glitch that
        /// takes the hero to her first (checkGlitchNeeded), the first or a later meeting with the Collector, and Mama Tick's
        /// entrance. On a guest the host's story decides. Returns false when this PC starts nothing.
        /// </summary>
        private bool TriggerStoryScene(Hook_HiddenTrigger.orig_trigger orig, HiddenTrigger? self, Entity? dh, string? eventId)
        {
            if (dh is Hero && _netRole == NetRole.Client && _net != null && self != null &&
                Servants.HoldServantIntro(_net, self, eventId, out _)) return false;
            if (eventId is not ("roomBerserk" or "checkGlitchNeeded" or "roomCollectorBoss" or "roomMamaTick") ||
                _netRole == NetRole.None || _net is not { IsAlive: true } || self is not { used: false })
            {
                orig(self!, dh!);
                return true;
            }

            // The partner's avatar is in the hero team, so it fires the zone as well. Native code casts it to Hero for the
            // glitch without asking (HiddenTrigger.hx:107). The other scenes ignore it.
            if (dh is not Hero && eventId == "checkGlitchNeeded")
                return false;
            if (dh is not Hero || _netRole != NetRole.Client)
            {
                orig(self, dh!);
                return true;
            }
            return TriggerWithHostStory(orig, self, dh, eventId);
        }

        // Apart from the check above, which runs every tick inside a zone: the closures below allocate.
        private bool TriggerWithHostStory(Hook_HiddenTrigger.orig_trigger orig, HiddenTrigger self, Entity dh, string eventId)
        {
            var user = self._level?.game?.user;
            switch (eventId)
            {
                case "checkGlitchNeeded": // FollowHostToClockTower goes when the host goes
                    self.used = true;
                    return false;
                case "roomBerserk" when CoopAdvancedHardening.ReadHostStory().KickBackDue:
                    self.used = true;
                    RefuseGuestRunEnd();
                    return false;
                case "roomBerserk":
                    RunWithHostCounter(user, "kickedBackByBerserk", true, () => orig(self, dh));
                    return true;
                case "roomCollectorBoss":
                    RunWithHostCounter(user, "collectorMet", StoryOf(self._level).CollectorMet, () => orig(self, dh));
                    return true;
                default:
                    RunWithHostTickPriest(user, StoryOf(self._level).TickPriestMet, () => orig(self, dh));
                    return true;
            }
        }

        // The Collector's room and his scene read the same counter: his NPC stands there only for the first meeting. The host's
        // counter changes as soon as he meets him, so the guest keeps the value that his own room was built with.
        private nint _storyLevel;
        private CoopAdvancedHardening.HostStory _storyAtBuild;

        private CoopAdvancedHardening.HostStory StoryOf(Level? level) =>
            level != null && level.HashlinkPointer == _storyLevel ? _storyAtBuild : default;

        // Runs in the constructor of the level. finalizeCreation places the boss.
        private void Hook_Level_spawnEntitiesInAllRooms(Hook_Level.orig_spawnEntitiesInAllRooms orig, Level self,
            dc.libs.Rand rng, dc.hl.types.ArrayObj rooms, LevelTransition transition)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction() && self.map?.id?.ToString() is "Observatory" or "SwampHeart")
            {
                _storyLevel = self.HashlinkPointer;
                _storyAtBuild = CoopAdvancedHardening.ReadHostStory();
            }
            else if (self.HashlinkPointer == _storyLevel)
                _storyLevel = 0; // a new level at an old address
            RunWithHostCounter(self.game?.user, "collectorMet", StoryOf(self).CollectorMet, () => orig(self, rng, rooms, transition));
        }

        private void Hook_Level_finalizeCreation(Hook_Level.orig_finalizeCreation orig, Level self) =>
            RunWithHostCounter(self.game?.user, "collectorMet", StoryOf(self).CollectorMet, () => orig(self));

        /// <summary>Runs native code with the host's value of a story counter. The guest's own progress is his: it is put back.</summary>
        private static void RunWithHostCounter(dc.User? user, string name, bool? host, Action native)
        {
            if (host is not { } value || user?.story?.counters is not { } counters ||
                (CoopAdvancedHardening.ReadStoryCounter(counters, name) == 1) == value)
            {
                native();
                return;
            }

            var key = name.AsHaxeString();
            var own = counters.exists(key) ? (object?)counters.get(key) : null;
            counters.set(key, value ? 1 : 0);
            try
            {
                native();
            }
            finally
            {
                if (own != null) counters.set(key, own);
                else counters.remove(key);
            }
        }

        private static void RunWithHostTickPriest(dc.User? user, bool? host, Action native)
        {
            if (host is not { } value || user?.story is not { } story)
            {
                native();
                return;
            }

            var priest = new NpcId.TickPriest();
            var own = story.getNpcProgress(priest) ?? 0;
            if ((own > 0) == value)
            {
                native();
                return;
            }

            story.setNpcProgress(priest, value ? 1 : 0);
            try
            {
                native();
            }
            finally
            {
                story.setNpcProgress(priest, own);
            }
        }

        private string _lastTracedCineTypeName = string.Empty;

        /// <summary>
        /// Diagnostic (boss-trace gated): logs every active-cinematic type change so cines the
        /// mod does not yet classify (e.g. the TimeKeeper phase transition) can be identified
        /// from a session log and then sorted into the intro/transition/death sets.
        /// </summary>
        private void TraceActiveCineTypeChange()
        {
            if (!BossSyncDiag.Enabled)
                return;

            try
            {
                var cine = dc.pr.Game.Class.ME?.curCine;
                var name = cine != null && !cine.destroyed ? (cine.GetType().Name ?? string.Empty) : string.Empty;
                if (string.Equals(name, _lastTracedCineTypeName, StringComparison.Ordinal))
                    return;

                _lastTracedCineTypeName = name;
                if (name.Length > 0)
                    BossSyncDiag.Trace("active cinematic type={Type}", name);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Re-target the level viewport at the local hero. A force-released cinematic can leave
        /// the camera parked on its cine focus for the rest of the fight otherwise.
        /// </summary>
        private void RestoreViewportToLocalHero()
        {
            try
            {
                var hero = me;
                if (hero == null || hero.destroyed)
                    return;

                var viewport = hero._level?.viewport;
                if (viewport != null && !ReferenceEquals(viewport.tracked, hero))
                    viewport.track(hero, true);
            }
            catch
            {
            }
        }

        private void Hook__BeholderDeath__constructor__(Hook__BeholderDeath.orig___constructor__ orig, BeholderDeath e, Beholder boss)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, boss);
        }

        private void Hook__GiantDeath__constructor__(Hook__GiantDeath.orig___constructor__ orig, GiantDeath e, Hero heroTarget)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, heroTarget);
        }

        private void Hook__GiantDeath4__constructor__(Hook__GiantDeath4.orig___constructor__ orig, GiantDeath4 e, Hero heroTarget)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, heroTarget);
        }

        private void Hook__KillKingCinem__constructor__(Hook__KillKingCinem.orig___constructor__ orig, KillKingCinem e, HlAction tween)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                // Throne.onActivate stopped the camera before this cine; only its tween re-tracks.
                RestoreViewportToLocalHero();
                return;
            }

            orig(e, tween);
            AnnounceHostScene(e);
        }

        private void Hook__KillQueenCinem__constructor__(Hook__KillQueenCinem.orig___constructor__ orig, KillQueenCinem e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
            AnnounceHostScene(e);
        }

        private void Hook__QueenDefeated__constructor__(Hook__QueenDefeated.orig___constructor__ orig, QueenDefeated e, Queen queen, HlAction dialogEnd)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, queen, dialogEnd);
        }

        private void Hook__KillDookuBeastCinem__constructor__(Hook__KillDookuBeastCinem.orig___constructor__ orig, KillDookuBeastCinem e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
            AnnounceHostScene(e);
        }

        private void Hook__FakeKillDooku__constructor__(Hook__FakeKillDooku.orig___constructor__ orig, FakeKillDooku e, Hero manager, DookuManager instant, Ref<bool> instantRef)
        {
            // FakeKillDooku is Dracula's PHASE 1 -> 2 TRANSITION, not a death cine. Suppressing it
            // on clients left them locked in phase 1 while the host moved on to DookuBeast — the
            // reported phase split — and the cross-form state that followed hard-crashed the game.
            // Every peer must run it natively; it is classified as an intro-type cine so the boss
            // is quarantined from sync while it plays and the stall watchdog guarantees release.
            orig(e, manager, instant, instantRef);
        }

        private void Hook__RichterDeath__constructor__(Hook__RichterDeath.orig___constructor__ orig, RichterDeath e, Hero lostBody, bool titleLib)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }
            // Richter.onDie builds this cine directly. Its HeroDeathBase part is skipped for a
            // local co-op death, so the rest of this constructor would use a half-built cine.
            if (SuppressVanillaHeroDeathCinematic(lostBody, e))
                return;

            orig(e, lostBody, titleLib);
        }

        private void Hook__EndCollectorPreSmash__constructor__(Hook__EndCollectorPreSmash.orig___constructor__ orig, EndCollectorPreSmash e, dc.en.mob.Boss boss, HlAction lt)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, boss, lt);
            AnnounceHostScene(e);
        }

        private void Hook__SmashCinem__constructor__(Hook__SmashCinem.orig___constructor__ orig, SmashCinem e, bool hasKingSkin, HlAction endCb)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e, hasKingSkin, endCb);
        }

        private void Hook__EndCollectorPostSmash__constructor__(Hook__EndCollectorPostSmash.orig___constructor__ orig, EndCollectorPostSmash e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
        }

        private void Hook__EndCollectorPostSmashKS__constructor__(Hook__EndCollectorPostSmashKS.orig___constructor__ orig, EndCollectorPostSmashKS e)
        {
            if (ShouldSuppressRemoteBossDeathCineConstruction())
            {
                SuppressRemoteBossDeathCineState(e);
                return;
            }

            orig(e);
        }
    }
}
