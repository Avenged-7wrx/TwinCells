using System.Diagnostics;
using System.Reflection;
using dc.en;
using dc.pr;
using ModCore.Utilities;
using dc.tool;
using HaxeProxy.Runtime;
using HaxeProxy.Runtime.Internals;
using HaxeProxy.Runtime.Internals.Cache;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.KingHead;
using DeadCellsMultiplayerMod.Tools;
using TwinCells.Diagnostics;

// Read peer identity and level under the receive lock. Apply only on the game thread.
// Keep at most two snapshots per peer, in last-arrival order (an item can move slots).
public sealed partial class NetNode
{
    private List<(RemoteWeaponSnapshot Item, int Seat, long World)>? _entryWeapons;

    internal void ClearEntryWeapons(HashSet<int>? keep = null)
    {
        if (_entryWeapons == null) return;
        if (keep == null) _entryWeapons.Clear();
        else
            for (int i = _entryWeapons.Count - 1; i >= 0; --i)
                if (!keep.Contains(_entryWeapons[i].Item.Id)) _entryWeapons.RemoveAt(i);
    }

    internal void DeferEntryWeapons()
    {
        lock (_sync)
        {
            if (!TryConsumeRemoteWeaponSnapshots(out var updates)) return;
            try
            {
                foreach (var item in updates)
                {
                    if (item.Slot is not (0 or 1) || !IsPlayerId(item.Id) || item.Id == id) continue;
                    var slots = _entryWeapons ??= new(2 * MaxClientSlots);
                    for (int i = 0; i < slots.Count; ++i)
                    {
                        var old = slots[i].Item;
                        if (old.Id != item.Id || old.Slot != item.Slot) continue;
                        slots.RemoveAt(i);
                        break;
                    }
                    slots.Add((item, SeatRevision(item.Id), _downedWorld));
                }
            }
            finally { ReleaseConsumedList(updates); }
        }
    }

    internal bool HasEntryWeapons => _entryWeapons is { Count: > 0 };

    internal void PrependEntryWeapons(string level, ref List<RemoteWeaponSnapshot> updates)
    {
        var slots = _entryWeapons!;
        lock (_sync)
        {
            for (int i = slots.Count - 1; i >= 0; --i)
            {
                var (item, seat, world) = slots[i];
                if (world != _downedWorld || seat != SeatRevision(item.Id) ||
                    string.IsNullOrWhiteSpace(level) || !_remotes.TryGetValue(item.Id, out var peer) ||
                    !peer.HasRemote || peer.AnnouncedLevelId != level) continue;

                bool superseded = false;
                foreach (var live in updates)
                    if (live.Id == item.Id && live.Slot == item.Slot) { superseded = true; break; }
                if (superseded) continue;
                // A consume without a fresh INV returns the shared empty list.
                if (ReferenceEquals(updates, EmptyListCache<RemoteWeaponSnapshot>.Instance))
                    updates = RentConsumedList<RemoteWeaponSnapshot>(slots.Count);
                updates.Insert(0, item);
            }
            slots.Clear();
        }
    }
}

namespace DeadCellsMultiplayerMod
{
    internal static class AnimCounters
    {
        internal static readonly PerfCounters.Counter Resends = new("resends");
        internal static readonly PerfCounters.Counter DedupSkips = new("dedupSkips");
        internal static readonly PerfCounters.Counter GuardSkips = new("guardSkips");

        static AnimCounters() => PerfCounters.Register("ANIM", Resends, DedupSkips, GuardSkips);
    }

    // Compose with the sprite's current alpha. Stop writing as soon as the reveal ends.
    internal struct SpriteFade
    {
        internal static Action<int>? FirstVisible;
        private IntPtr _sprite;
        private double _base, _applied;

        internal void Apply(dc.h2d.Object? sprite, double opacity)
        {
            if (sprite == null || (opacity >= 1 && _sprite == IntPtr.Zero)) return;
            double current = sprite.alpha;
            if (_sprite != sprite.HashlinkPointer || Math.Abs(current - _applied) > .000001)
                _base = current;
            _applied = _base * opacity;
            sprite.alpha = _applied;
            _sprite = opacity < 1 ? sprite.HashlinkPointer : IntPtr.Zero;
        }
    }

    internal struct DialogDownPose
    {
        internal bool Requested, Active;
        internal IntPtr Sprite, Group, Head;
        internal string? Label;
    }

    public partial class ModEntry
    {
        // Only used on the game thread, inside RunFramePresence.
        private static bool s_dialogPresence, s_dialogPoses;

        private static void FinishDialogPoses()
        {
            s_dialogPoses = false;
            for (int i = 0; i < clients.Length; i++)
            {
                var king = clients[i];
                if (king == null) continue;
                ref var pose = ref king.DialogDown;
                if (!pose.Requested && !pose.Active) continue;
                bool show = pose.Requested;
                pose.Requested = false;
                if (king.destroyed || king.spr is not { destroyed: false } sprite)
                {
                    pose = default;
                    continue;
                }
                s_dialogPoses |= show;
                try
                {
                    var label = clientLabels[i];
                    bool changed = !pose.Active || pose.Sprite != sprite.HashlinkPointer;
                    if (changed || !show || pose.Label != label)
                    {
                        _ghost.SetLabel(king, show ? (label ?? "Guest") + " [KO]" : label);
                        pose.Label = label;
                    }
                    // On UP never replace a newer movement. Skins without the group
                    // keep the full avatar and the KO label.
                    bool ownsGroup = !changed && pose.Group != IntPtr.Zero &&
                        pose.Group == sprite.groupName?.HashlinkPointer;
                    bool play = show ? changed || (pose.Group != IntPtr.Zero && !ownsGroup) : ownsGroup;
                    if (play)
                    {
                        var name = (show ? "lethalSlam" : "idle").AsHaxeString();
                        pose.Group = IntPtr.Zero;
                        if (sprite._animManager is { } manager && sprite.lib?.groups?.exists(name) == true)
                        {
                            var anim = manager.play(name, null, null);
                            if (show) anim.stopOnLastFrame(Ref<bool>.Null);
                            else anim.loop(null);
                            pose.Group = sprite.groupName?.HashlinkPointer ?? IntPtr.Zero;
                            clientLastBodyAnims[i] = null;
                        }
                    }
                    var head = clientHeads[i];
                    if (play || !show || pose.Head != (head?.HashlinkPointer ?? IntPtr.Zero))
                    {
                        head?.HideDialogHead(show && pose.Group != IntPtr.Zero);
                        pose.Head = head?.HashlinkPointer ?? IntPtr.Zero;
                        MarkGhostHeadDirty(i, immediate: true);
                    }
                    pose.Sprite = sprite.HashlinkPointer;
                }
                catch (Exception ex) { Serilog.Log.Warning(ex, "Dialog partner pose skipped"); }
                if (!show) pose = default;
                else pose.Active = true;
            }
        }

        private long _ignoreRemoteCombatUntilTicks;

        private bool IsRemoteCombatGraceActive()
        {
            return _ignoreRemoteCombatUntilTicks != 0 &&
                   Stopwatch.GetTimestamp() < _ignoreRemoteCombatUntilTicks;
        }

        private void UpdateGhostHeads()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var main = dc.Main.Class.ME;
            if (main == null || main.user == null)
            {
                return;
            }
            var ftime = dc.pr.Game.Class.ME.ftime;
            var now = Stopwatch.GetTimestamp();
            var activeClients = 0;
            var recreatedHeads = 0;
            var updatedHeadFx = 0;
            var throttledHeads = 0;
            for (int i = 0; i < clientHeads.Length; i++)
            {
                var client = clients[i];
                if (client == null)
                {
                    pendingClientHeadRecreate[i] = false;
                    ResetGhostHeadRuntimeState(i);
                    continue;
                }
                activeClients++;

                var attemptedRecreate = false;
                if (pendingClientHeadRecreate[i] && now >= clientNextHeadRecreateTick[i])
                {
                    attemptedRecreate = true;
                    var recreateStart = RuntimeHitchWatch.Start();
                    RecreateClientHead(i);
                    if (clientHeads[i] != null)
                        recreatedHeads++;
                    if (perfEnabled)
                        LogGhostRuntimeStepIfSlow(
                            "ModEntry.UpdateGhostHeads.RecreateClientHead",
                            recreateStart,
                            string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"slot={i} remoteId={clientIds[i]} pending={CountPendingClientHeadRecreate()}"));
                }

                var head = clientHeads[i];
                if (head == null)
                {
                    var hasKnownHead = !string.IsNullOrWhiteSpace(client.RemoteHeadSkinId) ||
                                       !string.IsNullOrWhiteSpace(clientHeadSkins[i]);
                    if (!attemptedRecreate &&
                        (pendingClientHeadRecreate[i] || hasKnownHead) &&
                        now >= clientNextHeadRecreateTick[i])
                    {
                        var recreateStart = RuntimeHitchWatch.Start();
                        RecreateClientHead(i);
                        if (clientHeads[i] != null)
                            recreatedHeads++;
                        if (perfEnabled)
                            LogGhostRuntimeStepIfSlow(
                                "ModEntry.UpdateGhostHeads.RecreateClientHead",
                                recreateStart,
                                string.Create(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    $"slot={i} remoteId={clientIds[i]} pending={CountPendingClientHeadRecreate()}"));
                    }
                    continue;
                }

                if (!ShouldUpdateGhostHead(i, client, now))
                {
                    throttledHeads++;
                    continue;
                }

                var fxStart = RuntimeHitchWatch.Start();
                head.updateHeadFx(ftime);
                clientHeadDirty[i] = false;
                clientNextHeadFxTick[i] = IsGhostHeadHighPriority(client)
                    ? 0
                    : now + (long)(Stopwatch.Frequency * GhostHeadDormantUpdateSeconds);
                updatedHeadFx++;
                if (perfEnabled)
                    LogGhostRuntimeStepIfSlow(
                        "ModEntry.UpdateGhostHeads.HeadFx",
                        fxStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"slot={i} remoteId={clientIds[i]}"));
            }

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if (perfEnabled && hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Logger,
                    "ModEntry.UpdateGhostHeads",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"activeClients={activeClients} updatedHeadFx={updatedHeadFx} recreatedHeads={recreatedHeads} throttledHeads={throttledHeads} pendingRecreate={CountPendingClientHeadRecreate()}"));
            }
        }

        private static void ResetGhostHeadRuntimeState(int slot)
        {
            if (slot < 0 || slot >= clientHeadDirty.Length)
                return;

            clientHeadDirty[slot] = false;
            clientNextHeadFxTick[slot] = 0;
            clientNextHeadRecreateTick[slot] = 0;
        }

        private static void MarkGhostHeadDirty(int slot, bool immediate)
        {
            if (slot < 0 || slot >= clientHeadDirty.Length)
                return;

            clientHeadDirty[slot] = true;
            if (immediate)
                clientNextHeadFxTick[slot] = 0;
        }

        private void ScheduleGhostHeadRecreate(int slot, bool immediate)
        {
            if (slot < 0 || slot >= pendingClientHeadRecreate.Length)
                return;

            pendingClientHeadRecreate[slot] = true;
            clientNextHeadRecreateTick[slot] = immediate
                ? 0
                : Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * GhostHeadRecreateRetrySeconds);
            MarkGhostHeadDirty(slot, immediate: true);
        }

        private static bool IsGhostHeadHighPriority(GhostKing client)
        {
            if (client == null)
                return false;

            try
            {
                return client.visible && client.isOnScreen && !client.isOutOfGame;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldUpdateGhostHead(int slot, GhostKing client, long now)
        {
            if (slot < 0 || slot >= clientHeadDirty.Length)
                return false;

            if (IsGhostHeadHighPriority(client))
                return true;

            return clientHeadDirty[slot] || now >= clientNextHeadFxTick[slot];
        }



        private void SendLevel(string lvl)
        {
            if (_netRole == NetRole.None) return;
            var net = _net;
            if (net == null) return;

            int senderId = net.id;
            if (senderId <= 0) return;
            if (!string.Equals(lvl, _localLastDoorMarkerLevelId, StringComparison.Ordinal))
                _localTeleport.Cut();
            net.LevelSend(senderId, lvl);
        }

        private void SendRoomTarget(string? targetLevelId, int targetRoomId, bool force)
        {
            if (_netRole == NetRole.None)
                return;

            var net = _net;
            if (net == null || net.id <= 0)
                return;
            if (targetRoomId < 0)
                return;

            var effectiveLevelId = string.IsNullOrWhiteSpace(targetLevelId)
                ? GetPresenceLevelId()
                : targetLevelId.Trim();
            if (string.IsNullOrWhiteSpace(effectiveLevelId))
                return;

            if (!force && net.HasSentInteractionRoom &&
                string.Equals(_lastDoorMarkerLevelId, effectiveLevelId, StringComparison.Ordinal) &&
                _lastDoorMarkerToken == targetRoomId)
            {
                return;
            }

            net.SendRoomTarget(effectiveLevelId, targetRoomId);
            _lastDoorMarkerLevelId = effectiveLevelId;
            _lastDoorMarkerToken = targetRoomId;
        }

        private void SendCurrentRoomTarget(bool force)
        {
            if (!TryGetCurrentVisibilityContext(out var targetLevelId, out var branchToken))
                return;

            RegisterLocalDoorMarker(targetLevelId, branchToken);
            SendRoomTarget(targetLevelId, branchToken, force);
        }

        // Same live-level preference and Trim as GetCurrentLevelId. Let it handle
        // unavailable native state and the stored levelId fallback during transitions.
        private string GetPresenceLevelId()
        {
            string? live;
            try { live = LevelIdCache.Get(me?._level); }
            catch { live = null; }
            return string.IsNullOrWhiteSpace(live) ? GetCurrentLevelId() : live.Trim();
        }

        private bool TryGetCurrentVisibilityContext(out string levelContextId, out int branchToken)
        {
            levelContextId = GetPresenceLevelId();
            branchToken = 0;

            Level? currentLevel = me?._level;
            if (currentLevel == null)
                currentLevel = game?.curLevel;

            if (currentLevel == null)
                return !string.IsNullOrWhiteSpace(levelContextId);

            var liveLevelId = LevelIdCache.Get(currentLevel);
            if (!string.IsNullOrWhiteSpace(liveLevelId))
                levelContextId = liveLevelId.Trim();

            if (string.IsNullOrWhiteSpace(levelContextId))
                return false;

            branchToken = ComputeLevelBranchToken(currentLevel, levelContextId);
            return branchToken >= 0;
        }

        internal int ComputeLevelBranchToken(Level currentLevel, string levelContextId)
        {
            try
            {
                if (!currentLevel.isSubLevel)
                    return 0;
            }
            catch
            {
                return 0;
            }

            unchecked
            {
                try
                {
                    var ownerGame = currentLevel.game ?? game;
                    var subLevels = ownerGame?.subLevels;
                    if (subLevels == null)
                        return ComputeStablePositiveToken($"SUB|{levelContextId}");

                    int targetUid;
                    try
                    {
                        targetUid = currentLevel.__uid;
                    }
                    catch
                    {
                        return ComputeStablePositiveToken($"SUB|{levelContextId}");
                    }

                    for (int i = 0; i < subLevels.length; i++)
                    {
                        try
                        {
                            if (subLevels.getDyn(i) is not Level candidate)
                                continue;

                            if (ReferenceEquals(candidate, currentLevel))
                                return i + 1;

                            if (candidate.__uid == targetUid)
                                return i + 1;
                        }
                        catch
                        {
                            continue;
                        }
                    }
                }
                catch
                {
                    return ComputeStablePositiveToken($"SUB|{levelContextId}");
                }

                return ComputeStablePositiveToken($"SUB|{levelContextId}");
            }
        }

        private static int ComputeStablePositiveToken(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return 0;

            unchecked
            {
                uint hash = 2166136261;
                for (int i = 0; i < key.Length; i++)
                {
                    hash ^= key[i];
                    hash *= 16777619;
                }

                var positive = (int)(hash & 0x7FFFFFFF);
                return positive == 0 ? 1 : positive;
            }
        }

        internal void GetLocalDoorMarker(out string level, out int token)
        {
            level = _localLastDoorMarkerLevelId;
            token = _localLastDoorMarkerToken;
        }

        private void RegisterLocalDoorMarker(string? levelId, int markerToken)
        {
            if (markerToken < 0)
                return;

            levelId = levelId?.Trim() ?? string.Empty;
            if (_localLastDoorMarkerLevelId != levelId || _localLastDoorMarkerToken != markerToken)
            {
                _localTeleport.Cut();
                _net?.CutPositionHistory();
                // Only a live level change retires held placements. A branch
                // marker in the same level and the first binding do not.
                if (!string.IsNullOrEmpty(_localLastDoorMarkerLevelId) && levelId.Length != 0 &&
                    _localLastDoorMarkerLevelId != levelId && _net is { IsHost: false } net)
                {
                    // A consumed placement can still be waiting for the hero to revive.
                    _heldBossHeroTeleport = null;
                    if (net.TryConsumeBossHeroTeleportEvents(out var stale))
                        NetNode.ReleaseConsumedList(stale);
                }
            }
            _localLastDoorMarkerLevelId = levelId;
            _localLastDoorMarkerToken = markerToken;
        }

        internal void ResetLocalHeroPositionSendCache() => _net?.ForceNextPosition();

        // Native onTeleportation can run on either side of the move. Keep one
        // previous sample in the same coordinate system as TickSend.
        private struct LocalTeleport
        {
            private double _lastX, _lastY, _fromX, _fromY;
            private string? _level;
            private long _until, _cutFramePlusOne, _bossCut;

            private static bool Moved(double dx, double dy) => dx * dx + dy * dy > 24 * 24;

            internal void Cut()
            {
                _until = 0;
                _level = null;
                _cutFramePlusOne = BootFrame + 1;
            }

            internal void Arm(double x, double y, long now)
            {
                if (_cutFramePlusOne == BootFrame + 1) return;
                bool moved = _level != null && Moved(x - _lastX, y - _lastY);
                _fromX = moved ? _lastX : x;
                _fromY = moved ? _lastY : y;
                _until = now + Stopwatch.Frequency;
            }

            internal bool Sample(NetNode net, double x, double y, string level, long bossCut)
            {
                // A received boss placement already marks its own POS segment.
                if ((_level != null && _level != level) || _bossCut != bossCut) Cut();
                _bossCut = bossCut;
                _level = level;
                _lastX = x;
                _lastY = y;
                if (_until == 0) return false;
                if (net.MotionNow() >= _until) { _until = 0; return false; }
                if (!Moved(x - _fromX, y - _fromY)) return false;
                _until = 0;
                return true;
            }
        }

        private LocalTeleport _localTeleport;

        private void SendHeroCoords()
        {
            var hero = me;
            var sprite = hero?.spr;
            if (_netRole == NetRole.None || _net == null || sprite == null) return;
            double x = sprite.x, y = sprite.y;
            var level = LevelIdCache.Get(hero!._level) ?? GetCurrentLevelId();
            if (_localTeleport.Sample(_net, x, y, level, _suppressBossTriggerNetSendUntilTick))
                _net.MarkPositionTeleport();
            _net.TickSend(x, y, hero.dir, level);
            MaybeReaffirmHeroAnim();
        }

        public static double[] rLastX = new double[NetNode.MaxClientSlots];
        public static double[] rLastY = new double[NetNode.MaxClientSlots];

        internal static bool TryGetClientIndex(int localId, int remoteId, out int index)
        {
            index = -1;
            if (localId <= 0 || remoteId <= 0 || remoteId == localId)
                return false;

            var mapped = remoteId < localId ? remoteId - 1 : remoteId - 2;
            if (mapped < 0 || mapped >= clients.Length)
                return false;

            index = mapped;
            return true;
        }

        internal static void SetClientSkin(int remoteId, string? skin)
        {
            var instance = Instance;
            if (instance == null)
                return;

            var net = _net;
            var localId = net?.id ?? 0;
            if (!TryGetClientIndex(localId, remoteId, out var index))
                return;

            var cleaned = NormalizeSkin(skin, "PrisonerDefault");
            var prev = clientSkins[index];
            clientSkins[index] = cleaned;

            // LobbyBeheaded reads the same per-client cache. Refresh the title UI even when the
            // GhostKing has not been created yet (the normal lobby connection case).
            MultiplayerModUI.Connection.ConnectionUI.NotifyConnectionsChanged();

            var client = clients[index];
            if (client != null && !IsRemoteKingTransitionActive)
            {
                if (!string.Equals(prev, cleaned, StringComparison.Ordinal) || client.spr == null)
                    s_pendingSkins |= 1 << index;
            }
        }

        // Presence runs right after the pump, so an ordinary frame shows the outfit at once. A local
        // scene cannot rebuild a head: there the whole old outfit stays until the scene is over.
        private static int s_pendingSkins;

        private void ApplyPendingSkins()
        {
            if (s_pendingSkins == 0) return;
            var pending = s_pendingSkins;
            s_pendingSkins = 0;
            for (int i = 0; i < clients.Length; i++)
            {
                if ((pending & (1 << i)) == 0 || clients[i] is not { } client || clientSkins[i] is not { } skin) continue;
                var old = client.spr;
                client.ApplyRemoteSkin(skin);
                if (client.spr is not { } sprite || sprite.HashlinkPointer == old?.HashlinkPointer) continue;
                // The head and the nickname hang under the removed sprite, and the new one is idle.
                ScheduleGhostHeadRecreate(i, immediate: true);
                _net?.ReofferBody(clientIds[i], newSprite: true);
                if (!string.IsNullOrWhiteSpace(clientLabels[i]))
                    _ghost?.SetLabel(client, clientLabels[i]);
            }
        }

        internal static void SetClientHeadSkin(int remoteId, string? skin)
        {
            var instance = Instance;
            if (instance == null)
                return;

            var net = _net;
            var localId = net?.id ?? 0;
            if (!TryGetClientIndex(localId, remoteId, out var index))
                return;

            var cleaned = NormalizeSkin(skin, "BaseFlame");
            var prev = clientHeadSkins[index];
            clientHeadSkins[index] = cleaned;

            MultiplayerModUI.Connection.ConnectionUI.NotifyConnectionsChanged();

            var client = clients[index];
            if (client != null)
                client.RemoteHeadSkinId = cleaned;

            if (!IsRemoteKingTransitionActive &&
                (!string.Equals(prev, cleaned, StringComparison.Ordinal) || client?.head == null))
                instance.ScheduleGhostHeadRecreate(index, immediate: true);
        }

        private static string NormalizeSkin(string? skin, string defaultSkin)
        {
            return string.IsNullOrWhiteSpace(skin) ? defaultSkin : skin.Replace("|", "/").Trim();
        }

        internal void RecreateClientHead(int slot)
        {
            if (IsRemoteKingTransitionActive)
                return;

            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            if (slot < 0 || slot >= clients.Length)
                return;

            var client = clients[slot];
            var localHero = me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            var localLevel = localHero?._level;
            if (client == null || localHero == null || localLevel == null || localLevel.game?.curCine != null || client.spr == null)
            {
                ScheduleGhostHeadRecreate(slot, immediate: false);
                return;
            }

            var existing = clientHeads[slot];
            var hadExisting = existing != null;
            if (existing != null)
            {
                existing.dispose();
                clientHeads[slot] = null;
            }

            var desiredHead = NormalizeSkin(client.RemoteHeadSkinId, "BaseFlame");
            var previousGlobalHead = remoteHeadSkin;
            remoteHeadSkin = desiredHead;
            try
            {
                bool fromUI = false;
                var attachRoot = new dc.h2d.Object(client.spr);
                var newHead = new Kinghead(localHero, client, localLevel);
                newHead.init(localLevel, attachRoot, Ref<bool>.From(ref fromUI));
                clientHeads[slot] = newHead;
                client.head = newHead;
                clientLastHeadAnims[slot] = null;
                pendingClientHeadRecreate[slot] = false;
                clientNextHeadRecreateTick[slot] = 0;
                MarkGhostHeadDirty(slot, immediate: true);
            }
            finally
            {
                remoteHeadSkin = previousGlobalHead;
            }

            if (perfEnabled)
                LogGhostRuntimeStepIfSlow(
                    "ModEntry.RecreateClientHead",
                    hitchStart,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"slot={slot} remoteId={clientIds[slot]} hadExisting={(hadExisting ? 1 : 0)} desiredHead={desiredHead}"));
        }

        internal static void PlaceRemoteSprite(NetNode net, int id, GhostKing king, long now,
            double rawX, double rawY, double yOffset, bool interpolate) =>
            PlaceMotionSprite(net, id, king, now, rawX, rawY, yOffset, interpolate, false);

        internal static void PlaceMotionSprite(NetNode net, int id, GhostKing king, long now,
            double rawX, double rawY, double yOffset, bool interpolate, bool pin, bool downedView = false)
        {
            var sprite = king.spr;
            if (sprite == null) return;
            king.MotionTransition = net.PresentPosition(id, now, interpolate, rawX, rawY, yOffset,
                king.MotionSolid, king.MotionSprite != sprite.HashlinkPointer, pin,
                out double x, out double y, out double opacity, downedView,
                s_dialogPresence || king.DialogDown.Active, out king.DialogDown.Requested);
            if (king.DialogDown.Requested) s_dialogPoses = true;
            king.MotionSprite = sprite.HashlinkPointer;
            king.MotionFade.Apply(sprite, opacity);
            sprite.x = x;
            sprite.y = y;
            if (opacity > 0) SpriteFade.FirstVisible?.Invoke(id);
        }

        private static bool NeedsReviveRenderRepair(int slot, GhostKing client)
        {
            var sprite = client.spr;
            return sprite == null || !client.visible || !sprite.visible || client.isOutOfGame ||
                clientHeads[slot] == null || client.head == null || client.MotionSprite != sprite.HashlinkPointer;
        }

        // The cinematic presenter sets dir outside this cache. All three wire values,
        // including zero, must be written on the first ordinary presentation afterwards.
        internal static void InvalidatePresentedDir(int slot) => clientLastDirs[slot] = int.MinValue;

        // The partner of a host who plays on alone is at the title or in the lobby, still connected, and his last pose is still
        // here. In this world he has no body that enemies could fight, in a scene of the host as well. His next world brings him back.
        private void RemoveAbsentPartner(NetNode net)
        {
            if (_remoteDowned.Count != 0) PruneRemoteDownedStates(net);
            for (int i = 0; i < clients.Length; i++)
            {
                if (clients[i] is not { } absent) continue;
                absent._targetable = false;
                QueueClientDisposeWithTransition(i);
            }
        }

        internal void ReceiveGhostCoords()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var net = _net;
            var ghost = _ghost;
            if (net == null || me == null || ghost == null) return;

            // Buffer snapshots while native code replaces or resumes the display tree. Creating a
            // GhostKing in this window can attach it to the outgoing level and break the return path.
            if (IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked)
                return;


            if (!net.ConsumeRemoteSnapshot(out var remotes, forPlacement: true))
                return;

            try
            {
                var localId = net.id;
                var localLevelId = GetPresenceLevelId();
                if (string.IsNullOrWhiteSpace(localLevelId))
                    localLevelId = LevelIdCache.Get(me._level) ?? string.Empty;

                long drawTime = FrameTicks ?? net.MotionNow();
                var createdSlots = 0;
                var updatedLabels = 0;
                var playedAnims = 0;
                var playedHeadAnims = 0;
                var disposedSlots = 0;

                foreach (var remote in remotes)
                {
                    var remoteStart = RuntimeHitchWatch.Start();
                    if (!TryGetClientIndex(localId, remote.Id, out var index))
                        continue;

                    remotePlayerId = remote.Id;
                    clientIds[index] = remote.Id;
                    ProcessRemoteDoorMarker(remote);
                    if (!ShouldKeepRemoteKingVisibleInRoom(remote, localLevelId))
                    {
                        QueueClientDisposeWithTransition(index);
                        disposedSlots++;
                        if (perfEnabled)
                            LogGhostRuntimeStepIfSlow(
                                "ModEntry.ReceiveGhostCoords.Remote",
                                remoteStart,
                                string.Create(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    $"remoteId={remote.Id} slot={index} disposed=1 headAnim={(remote.HasHeadAnim ? 1 : 0)}"));
                        continue;
                    }

                    CancelPendingClientDispose(index);

                    var hadClientBefore = clients[index] != null;
                    var client = EnsureClientKingSlot(index);
                    if (client == null)
                        continue;
                    if (!hadClientBefore)
                    {
                        createdSlots++;
                        MarkGhostHeadDirty(index, immediate: true);
                    }

                    var drawX = remote.X;
                    var drawY = remote.Y - 0.2d;
                    var useDownedOffset = false;
                    var headDirty = !hadClientBefore;
                    if (_remoteDowned.TryGetValue(remote.Id, out var downed))
                    {
                        var currentLevelId = GetPresenceLevelId();
                        if (string.IsNullOrEmpty(currentLevelId) ||
                            string.IsNullOrEmpty(downed.LevelId) ||
                            string.Equals(currentLevelId, downed.LevelId, StringComparison.Ordinal))
                        {
                            drawX = downed.X;
                            drawY = downed.Y;
                            useDownedOffset = true;
                            if (_remoteDownedCines.TryGetValue(remote.Id, out var downedCine) &&
                                downedCine != null &&
                                !downedCine.destroyed)
                            {
                                downedCine.UpdateTarget(drawX, drawY, remote.Dir);
                            }
                        }
                    }

                    if (useDownedOffset)
                        drawY -= DownedGhostBodyYOffsetPx;

                    var wasUsingDownedOffset = clientLastDownedOffsets[index];
                    if (wasUsingDownedOffset != useDownedOffset)
                    {
                        client._targetable = !useDownedOffset;
                        clientLastDownedOffsets[index] = useDownedOffset;
                        headDirty = true;
                    }

                    // The marker grace protects visibility even after motion has resumed.
                    // PlaceMotionSprite remembers the last sprite presented for this king.
                    var grace = !useDownedOffset && IsRemoteReviveVisibilityGraceActive(remote.Id);
                    if (!useDownedOffset && (wasUsingDownedOffset || (grace && NeedsReviveRenderRepair(index, client))))
                    {
                        RestoreRemoteKingRenderAfterRevive(
                            index,
                            client,
                            drawX,
                            drawY,
                            wasUsingDownedOffset ? "snapshot-transition" : "snapshot-grace");
                    }

                    // Always re-apply remote Y (and X). GhostKing physics can drift between
                    // snapshots; skipping unchanged coords left peers floating/sinking.
                    client.setPosPixel(drawX, drawY);
                    var interpolate = !useDownedOffset && !wasUsingDownedOffset &&
                        (!grace || net.HasFreshPoseSamples(remote.Id, 2));
                    PlaceMotionSprite(net, remote.Id, client, drawTime, drawX, drawY, -0.2d,
                        interpolate, false, useDownedOffset);
                    if (grace && interpolate && client.spr != null)
                        _recovery.RemoteResume(remote.Id);
                    LocalView?.Invoke(net, remote.Id, downed == null && hadClientBefore && remote.HasRoom);
                    var visibleX = client.spr?.x ?? drawX;
                    var visibleY = client.spr?.y ?? drawY;
                    // ShouldUpdateGhostHead already runs every visible frame, including reveal.
                    // Motion alone must not bypass the dormant interval or clear urgent dirtiness.
                    rLastX[index] = visibleX;
                    rLastY[index] = visibleY;

                    var weapons = client.kingWeaponsManager;
                    var body = net.TakePresentedBody(remote, drawTime, interpolate,
                        weapons?.HasQueuedPress == true, weapons?.IsMeleeSwingActive == true, out int facing);
                    if (!hadClientBefore || clientLastDirs[index] != facing)
                    {
                        client.dir = facing;
                        if (weapons?.IsMeleeSwingActive == true) FaceSwingFx(client, facing);
                        clientLastDirs[index] = facing;
                        headDirty = true;
                    }

                    var newLabel = BuildRemoteLabel(remote.Id, remote.Username);
                    if (!string.Equals(clientLabels[index], newLabel, StringComparison.Ordinal))
                    {
                        var labelStart = RuntimeHitchWatch.Start();
                        ghost.SetLabel(client, newLabel);
                        clientLabels[index] = newLabel;
                        updatedLabels++;
                        if (perfEnabled)
                            LogGhostRuntimeStepIfSlow(
                                "ModEntry.ReceiveGhostCoords.SetLabel",
                                labelStart,
                                string.Create(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    $"remoteId={remote.Id} slot={index} label={newLabel}"));
                    }

                    if ((body.Name != null || remote.HasHeadAnim) && client.destroyed)
                        continue;
                    if (!string.IsNullOrWhiteSpace(body.Name) && client.spr?._animManager != null)
                    {
                        if (weapons != null) weapons.OfferedAt = body.Time;
                        if (ShouldPlayGhostBodyAnim(index, client.kingWeaponsManager, body.Name, body.Queue, body.G))
                        {
                            var animStart = RuntimeHitchWatch.Start();
                            ApplyGhostBodyAnim(index, client, body.Name, body.Queue, body.G);
                            net.AckAnimation(remote.Id);
                            playedAnims++;
                            headDirty = true;
                            if (perfEnabled)
                                LogGhostRuntimeStepIfSlow(
                                    "ModEntry.ReceiveGhostCoords.PlayGhostAnim",
                                    animStart,
                                    string.Create(
                                        System.Globalization.CultureInfo.InvariantCulture,
                                        $"remoteId={remote.Id} slot={index} anim={body.Name}"));
                        }
                        else net.RetireAnimationOffer(remote.Id, weapons?.Defers(body.Name) == true);
                    }

                    var previousHead = clientLastHeadAnims[index];
                    if (remote.HasHeadAnim &&
                        !string.IsNullOrWhiteSpace(remote.HeadAnim) &&
                        !string.Equals(clientLastHeadAnims[index], remote.HeadAnim, StringComparison.Ordinal))
                    {
                        var headAnimStart = RuntimeHitchWatch.Start();
                        if (PlayGhostHeadAnim(client, remote.HeadAnim))
                        {
                            clientLastHeadAnims[index] = remote.HeadAnim;
                            playedHeadAnims++;
                            headDirty = true;
                        }
                        if (perfEnabled)
                            LogGhostRuntimeStepIfSlow(
                                "ModEntry.ReceiveGhostCoords.PlayGhostHeadAnim",
                                headAnimStart,
                                string.Create(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    $"remoteId={remote.Id} slot={index} anim={remote.HeadAnim}"));
                    }
                    // A matching refresh refers to a successful play on this shell. Keep its
                    // string reference so unchanged frames need neither replay nor a lock.
                    if (remote.HasHeadAnim && remote.HeadAnim != null && !ReferenceEquals(previousHead, remote.HeadAnim) &&
                        clientLastHeadAnims[index] == remote.HeadAnim && client.head?.customHeadSpr?._animManager != null)
                    {
                        clientLastHeadAnims[index] = remote.HeadAnim;
                        net.AckHeadAnimation(remote.Id, remote.HeadAnim);
                    }

                    if (perfEnabled)
                        LogGhostRuntimeStepIfSlow(
                            "ModEntry.ReceiveGhostCoords.Remote",
                            remoteStart,
                            string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                    $"remoteId={remote.Id} slot={index} created={(hadClientBefore ? 0 : 1)} downed={(useDownedOffset ? 1 : 0)} anim={(body.Name != null ? 1 : 0)} headAnim={(remote.HasHeadAnim ? 1 : 0)}"));

                    if (headDirty)
                        MarkGhostHeadDirty(index, immediate: true);
                }

                var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
                if (perfEnabled && hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
                {
                    RuntimeHitchWatch.LogSlow(
                        Logger,
                        "ModEntry.ReceiveGhostCoords",
                        hitchMs,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"remotes={remotes.Count} createdSlots={createdSlots} updatedLabels={updatedLabels} playedAnims={playedAnims} playedHeadAnims={playedHeadAnims} disposedSlots={disposedSlots}"));
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(remotes);
            }
        }

        internal bool ShouldKeepRemoteKingVisibleInRoom(NetNode.RemoteSnapshot remote, string localLevelId)
        {
            // A downed state carries an authoritative safe revive anchor. Pit/lava deaths can
            // briefly leave the normal room marker pointing at an invalid branch, so never dispose
            // the remote shell while that same-level corpse must remain visible and revivable.
            if (IsRemoteDownedVisibleInCurrentLevel(remote.Id, localLevelId))
                return true;

            // After revive, allow a short marker-settle window and force the existing shell visible.
            if (IsRemoteReviveVisibilityGraceActive(remote.Id))
                return true;

            if (!string.IsNullOrWhiteSpace(localLevelId) &&
                !string.IsNullOrWhiteSpace(remote.LevelId) &&
                !string.Equals(remote.LevelId, localLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            // Room marker replication is noisy around Continue/LoadSave and level bootstrap and can
            // briefly diverge even when both players share the same map. Prefer level-only
            // visibility so a fresh GhostKing can spawn after continue instead of being disposed.
            return true;
        }

        private void ProcessRemoteDoorMarker(NetNode.RemoteSnapshot remote)
        {
            if (!remote.HasRoom ||
                !remote.RoomId.HasValue ||
                remote.RoomId.Value < 0 ||
                string.IsNullOrWhiteSpace(remote.RoomLevelId))
            {
                return;
            }

            var markerToken = remote.RoomId.Value;
            var markerLevelId = remote.RoomLevelId.Trim();
            if (string.IsNullOrWhiteSpace(markerLevelId))
                return;

            if (_remoteLastDoorMarkers.TryGetValue(remote.Id, out var last) &&
                last != null &&
                last.MarkerToken == markerToken &&
                string.Equals(last.LevelId, markerLevelId, StringComparison.Ordinal))
            {
                return;
            }

            _remoteLastDoorMarkers[remote.Id] = new RemoteDoorMarkerState
            {
                MarkerToken = markerToken,
                LevelId = markerLevelId,
                UpdatedAtTicks = Stopwatch.GetTimestamp()
            };

        }

        private void QueueClientDisposeWithTransition(int slot)
        {
            if (slot < 0 || slot >= clients.Length)
                return;

            var client = clients[slot];
            if (client == null)
            {
                DisposeClientSlot(slot, clearIdentity: false);
                return;
            }

            if (!_pendingClientDisposeTicks.TryGetValue(slot, out var startedAtTicks))
            {
                _pendingClientDisposeTicks[slot] = Stopwatch.GetTimestamp();
                client.spr?._animManager?.play("walkOut".AsHaxeString(), null, null);
                return;
            }

            var elapsed = Stopwatch.GetElapsedTime(startedAtTicks).TotalSeconds;
            if (elapsed < ClientDisposeTransitionSeconds)
                return;

            DisposeClientSlot(slot, clearIdentity: false);
        }

        private void CancelPendingClientDispose(int slot)
        {
            _pendingClientDisposeTicks.Remove(slot);
        }

        // #15826 walks level.entities. Veto only the fire's decision, without touching
        // the list or interfering with level disposal. A native wrapper can be a KingSkin.
        internal static bool LighthouseCanDestroy(dc.level.disp.Hook_Lighthouse.orig_canBeDestroy orig,
            dc.level.disp.Lighthouse level, dc.Entity entity)
        {
            if (entity is KingSkin)
                foreach (var avatar in clients)
                    if (avatar != null && (ReferenceEquals(entity, avatar) ||
                        (entity.HashlinkPointer != IntPtr.Zero && entity.HashlinkPointer == avatar.HashlinkPointer)))
                        return false;
            return orig(level, entity);
        }

        private long[]? _nextKingRepair;

        internal GhostKing? EnsureClientKingSlot(int slot)
        {
            var existingDuringTransition = slot >= 0 && slot < clients.Length ? clients[slot] : null;
            if (IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked)
                return existingDuringTransition is { destroyed: false } ? existingDuringTransition : null;

            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            if (slot < 0 || slot >= clients.Length)
                return null;

            var existing = clients[slot];
            if (existing is { destroyed: false })
                return existing;

            if (existing != null || _nextKingRepair?[slot] > 0)
            {
                var now = Stopwatch.GetTimestamp();
                _nextKingRepair ??= new long[clients.Length];
                if (now < _nextKingRepair[slot]) return null;
                if (existing != null)
                {
                    // Its native GC owns the body already. Retire the separate head and
                    // the animation caches, preserving the peer, label and cosmetics.
                    clients[slot] = null!;
                    DisposeClientSlot(slot, clearIdentity: false);
                }
                _nextKingRepair[slot] = now + Stopwatch.Frequency;
            }

            if (_ghost == null || me == null || me._level == null)
                return null;

            GhostKing created;
            try
            {
                created = _ghost.CreateGhostKing(me._level);
            }
            catch (Exception ex)
            {
                Logger.Warning(
                    "[NetMod] Failed to create remote GhostKing slot={Slot} remoteId={RemoteId}: {Message}",
                    slot,
                    clientIds[slot],
                    ex.Message);
                return null;
            }

            clients[slot] = created;
            Logger.Information(
                "[NetMod] Created remote GhostKing slot={Slot} remoteId={RemoteId} level={LevelId}",
                slot,
                clientIds[slot],
                LevelIdCache.Get(me._level) ?? "?");

            var knownSkin = clientSkins[slot];
            if (!string.IsNullOrWhiteSpace(knownSkin))
                created.ApplyRemoteSkin(knownSkin);

            var knownHead = clientHeadSkins[slot];
            created.RemoteHeadSkinId = NormalizeSkin(
                !string.IsNullOrWhiteSpace(knownHead) ? knownHead : remoteHeadSkin,
                "BaseFlame");
            RecreateClientHead(slot);
            MarkGhostHeadDirty(slot, immediate: true);

            if (!string.IsNullOrWhiteSpace(clientLabels[slot]))
                _ghost.SetLabel(created, clientLabels[slot]);

            ApplyCachedRemoteDiveSkillInfoIfAny(clientIds[slot], created);
            ApplyArrivalCombat(slot, created);
            _net?.ReofferBody(clientIds[slot], newSprite: true);

            try
            {
                var net = LobbySession.NetRef;
                if (net != null && net.IsAlive && net.IsHost && clientIds[slot] > 0)
                {
                    global::DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization
                        .NotifyPlayerCombatStateChanged("remote-player-representation-recreated");
                }
            }
            catch
            {
            }

            if (perfEnabled)
                LogGhostRuntimeStepIfSlow(
                    "ModEntry.EnsureClientKingSlot",
                    hitchStart,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"slot={slot} remoteId={clientIds[slot]} created=1 skin={(string.IsNullOrWhiteSpace(knownSkin) ? 0 : 1)} head={(string.IsNullOrWhiteSpace(knownHead) ? 0 : 1)}"));

            return created;
        }

        private static MethodInfo? FindRuntimeParameterlessMethod(object process, string methodName)
        {
            const BindingFlags flags =
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;

            for (global::System.Type? type = process.GetType(); type != null; type = type.BaseType)
            {
                var method = type.GetMethod(
                    methodName,
                    flags,
                    binder: null,
                    types: global::System.Type.EmptyTypes,
                    modifiers: null);
                if (method != null)
                    return method;
            }

            return null;
        }

        private static bool TryDisposeRuntimeProcessImmediately(object? process)
        {
            if (process == null)
                return true;

            try
            {
                var destroy = FindRuntimeParameterlessMethod(process, "destroy");
                try { destroy?.Invoke(process, null); } catch { }

                var disposeImmediately =
                    FindRuntimeParameterlessMethod(process, "disposeImmediately");
                if (disposeImmediately == null)
                    return false;

                disposeImmediately.Invoke(process, null);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static ObjFieldInfoCache _cachedProcessControllerField;
        private const int HomunculusEntityClassId = 17969;

        /// <summary>
        /// Assigns a live ControllerAccess to a mod-created Process (GameCinematic / ui.Process).
        /// Some native onDispose paths (and cines that assume Game.controller) read controller
        /// state during teardown. Vanilla process types install a controller during init();
        /// mod-created cines and UI processes may not, so giving the proxy a controller before
        /// dispose keeps those paths on the normal vanilla route.
        /// </summary>
        public static bool TryAssignProcessController(object? process, dc.pr.Game? game)
        {
            if (process == null || game == null)
                return false;

            try
            {
                var controller = game.controller;
                if (controller == null)
                    return false;

                HaxeProxyHelper.SetFieldById(
                    (HaxeProxyBase)(object)process,
                    controller,
                    "controller",
                    ref _cachedProcessControllerField);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static ObjFieldInfoCache _cachedProcessDestroyedField;

        public static bool TryReadProcessDestroyed(object? process)
        {
            if (process == null)
                return false;

            try
            {
                var raw = HaxeProxyHelper.GetFieldById<object>(
                    (HaxeProxyBase)(object)process,
                    "destroyed",
                    ref _cachedProcessDestroyedField);
                if (raw is bool b)
                    return b;
                if (raw is int i)
                    return i != 0;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static ObjFieldInfoCache _cachedProcessControllerReadField;

        public static bool TryReadProcessControllerNull(object? process)
        {
            if (process == null)
                return true;

            try
            {
                var raw = HaxeProxyHelper.GetFieldById<object>(
                    (HaxeProxyBase)(object)process,
                    "controller",
                    ref _cachedProcessControllerReadField);
                return raw == null;
            }
            catch
            {
                return true;
            }
        }

        private static ObjFieldInfoCache _cachedProcessChildrenField;

        /// <summary>
        /// Homunculus.dispose always ends with `game.hero.controller.manualLock = false` with no
        /// null check. During Level.onDispose → runEntitiesGC that becomes
        /// `Null access .manualLock` whenever the live hero has no ControllerAccess (mid-run
        /// restart, half-inited puppet, or hero disposed earlier in the same GC pass). Dispose
        /// Homunculi first while we can still heal hero.controller, then strip them from the
        /// level collections so the native GC pass cannot hit the bad path.
        /// </summary>
        internal static void PrepareLevelProcessTeardown(Level? level, string context)
        {
            var game = level?.game ?? dc.pr.Game.Class.ME;
            try { LogProcessTeardownDiagnostics(context, game, level); } catch { }

            try { EnsureHeroControllerForTeardown(game); } catch { }
            try { SafeDisposeHomunculiForTeardown(level, game, context); } catch { }
        }

        private static void EnsureHeroControllerForTeardown(dc.pr.Game? game)
        {
            if (game == null)
                return;

            dc.en.Hero? hero = null;
            try { hero = game.hero; } catch { }
            if (hero == null)
                return;

            try
            {
                if (hero.controller != null)
                    return;
            }
            catch
            {
                return;
            }

            try
            {
                var bootController = dc.Boot.Class.ME?.controller;
                if (bootController == null)
                    return;

                hero.controller = bootController.createAccess("hero".AsHaxeString(), null);
                ModEntry.Instance?.Logger?.Warning(
                    "[ProcessTeardown] healed null hero.controller before level teardown");
            }
            catch (Exception ex)
            {
                ModEntry.Instance?.Logger?.Warning(
                    "[ProcessTeardown] failed to heal hero.controller: {Message}",
                    ex.Message);
            }
        }

        private static void SafeDisposeHomunculiForTeardown(
            Level? level,
            dc.pr.Game? game,
            string context)
        {
            if (level == null)
                return;

            var found = new HashSet<dc.en.Homunculus>();
            CollectHomunculi(level.entities, found);
            CollectHomunculi(level.qTreeEntities, found);
            CollectHomunculi(level.entitiesGC, found);
            CollectHomunculi(level.savedEntities, found);

            try
            {
                if (level.entitiesByClass?.get(HomunculusEntityClassId) is dc.hl.types.ArrayObj bucket)
                    CollectHomunculi(bucket, found);
            }
            catch
            {
            }

            if (found.Count == 0)
                return;

            EnsureHeroControllerForTeardown(game);

            var disposed = 0;
            foreach (var hom in found)
            {
                if (hom == null)
                    continue;

                try
                {
                    try { RemoveHomunculusFromLevelCollections(level, hom); } catch { }

                    try
                    {
                        if (!hom.destroyed)
                            hom.destroy();
                    }
                    catch
                    {
                    }

                    // Prefer native dispose only when hero.controller is safe; otherwise strip
                    // the entity without invoking the unconditional manualLock write.
                    var heroControllerSafe = false;
                    try { heroControllerSafe = game?.hero?.controller != null; } catch { }

                    if (heroControllerSafe)
                    {
                        try { hom.dispose(); } catch { }
                    }

                    disposed++;
                }
                catch
                {
                }
            }

            ModEntry.Instance?.Logger?.Warning(
                "[ProcessTeardown][{Context}] pre-disposed Homunculus count={Count}",
                context,
                disposed);
        }

        private static void CollectHomunculi(dc.hl.types.ArrayObj? entries, HashSet<dc.en.Homunculus> into)
        {
            if (entries == null)
                return;

            try
            {
                for (var i = 0; i < entries.length; i++)
                {
                    if (entries.getDyn(i) is dc.en.Homunculus hom)
                        into.Add(hom);
                }
            }
            catch
            {
            }
        }

        private static void RemoveHomunculusFromLevelCollections(Level level, dc.en.Homunculus hom)
        {
            try { level.entities?.remove(hom); } catch { }
            try { level.qTreeEntities?.remove(hom); } catch { }
            try { level.savedEntities?.remove(hom); } catch { }
            try { level.entitiesGC?.remove(hom); } catch { }

            try
            {
                if (level.entitiesByClass?.get(HomunculusEntityClassId) is dc.hl.types.ArrayObj bucket)
                    bucket.remove(hom);
            }
            catch
            {
            }
        }

        internal static void LogProcessTeardownDiagnostics(
            string context,
            dc.pr.Game? game,
            Level? level = null)
        {
            try
            {
                var log = ModEntry.Instance?.Logger;
                if (log == null)
                    return;

                var cine = game?.curCine;
                var hero = game?.hero;
                var heroControllerNull = true;
                try { heroControllerNull = hero?.controller == null; } catch { }

                var homunculusCount = 0;
                try
                {
                    if (level?.entitiesByClass?.get(HomunculusEntityClassId) is dc.hl.types.ArrayObj bucket)
                        homunculusCount = bucket.length;
                }
                catch
                {
                }

                bool abnormalCine = cine != null && cine is not dc.cine.LevelTransition;
                bool warn = TwinCells.Platform.SwitchTable.Partner.Probe || homunculusCount > 0 || heroControllerNull || abnormalCine;
                if (warn)
                    log.Warning(
                        "[ProcessTeardown][{Context}] game={Game} gameControllerNull={GameCtrlNull} hero={Hero} heroControllerNull={HeroCtrlNull} homunculus={HomCount} curCine={Cine} curCineDestroyed={Destroyed} curCineControllerNull={ControllerNull}",
                        context,
                        game?.GetType().Name,
                        game?.controller == null,
                        hero?.GetType().Name,
                        heroControllerNull,
                        homunculusCount,
                        cine?.GetType().Name,
                        TryReadProcessDestroyed(cine),
                        TryReadProcessControllerNull(cine));

                var roots = dc.libs.Process.Class.ROOTS;
                if (roots == null)
                    return;

                var list = roots.array;
                var destroyedWithNullController = 0;
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                        WalkProcessDiagnostics(list[i], 0, ref destroyedWithNullController);
                }

                if (warn || destroyedWithNullController > 0)
                    log.Warning(
                        "[ProcessTeardown][{Context}] process-tree scan done; destroyedWithNullController={Count}",
                        context,
                        destroyedWithNullController);
            }
            catch
            {
            }
        }

        private static void WalkProcessDiagnostics(object? process, int depth, ref int destroyedCount)
        {
            if (process == null || depth > 12)
                return;

            try
            {
                if (TryReadProcessDestroyed(process) && TryReadProcessControllerNull(process))
                {
                    destroyedCount++;
                    ModEntry.Instance?.Logger?.Warning(
                        "[ProcessTeardown] destroyed+null-controller process depth={Depth} type={Type}",
                        depth,
                        process.GetType().FullName);
                }

                var childrenObj = HaxeProxyHelper.GetFieldById<object>(
                    (HaxeProxyBase)(object)process,
                    "children",
                    ref _cachedProcessChildrenField);
                if (childrenObj is not dc.hl.types.ArrayObj children)
                    return;

                var list = children.array;
                if (list == null)
                    return;

                for (int i = 0; i < list.Count; i++)
                    WalkProcessDiagnostics(list[i], depth + 1, ref destroyedCount);
            }
            catch
            {
            }
        }

        internal void DisposeClientSlotForSubLevelTransition(int slot, bool clearIdentity)
        {
            if (slot < 0 || slot >= clients.Length)
                return;

            arrivalCombat[slot] = default;
            _pendingClientDisposeTicks.Remove(slot);

            var previousRemoteId = clientIds[slot];

            var head = clientHeads[slot];
            clientHeads[slot] = null;
            if (head != null && !TryDisposeRuntimeProcessImmediately(head))
            {
                try { head.dispose(); } catch { }
            }
            pendingClientHeadRecreate[slot] = false;
            ResetGhostHeadRuntimeState(slot);

            GhostKing? client = clients[slot];
            clients[slot] = null!;
            if (client != null)
            {
                try { client.PrepareForNetworkTransition(); } catch { }
                try { client.visible = false; } catch { }

                if (!TryDisposeRuntimeProcessImmediately(client))
                {
                    try { client.destroy(); } catch { }
                    try
                    {
                        EnsureGhostKingRenderSafe(
                            client,
                            "DisposeClientSlot.runtime-immediate-unavailable",
                            detachForTransition: true);
                    }
                    catch { }
                }
            }
            clientLastBodyAnims[slot] = null;
            clientLastBodyAnimQueues[slot] = null;
            clientLastBodyAnimGs[slot] = null;
            clientLastHeadAnims[slot] = null;
            clientLastDirs[slot] = 0;
            clientLastDownedOffsets[slot] = false;
            rLastX[slot] = 0;
            rLastY[slot] = 0;

            if (!clearIdentity)
                return;

            if (previousRemoteId > 0)
            {
                _remoteLastDoorMarkers.Remove(previousRemoteId);
                ClearCachedRemoteDiveSkillInfo(previousRemoteId);
            }

            clientIds[slot] = 0;
            clientLabels[slot] = null;
        }

        /// <summary>
        /// GhostHero.PurgeGhostKingsFromCurrentGame destroys GhostKing runtime entities before
        /// Dead Cells serializes a save. The purge happens outside the normal slot disposer, so
        /// the clients[] array can otherwise keep pointing at the destroyed GhostKing forever.
        /// That stale non-null slot prevents EnsureClientKingSlot from creating a replacement
        /// after save-triggering sublevel transitions such as the Giant door.
        ///
        /// Clear only runtime/render references here. Network identity, labels and cosmetics are
        /// deliberately retained so the next cached remote snapshot can rebuild the visual shell
        /// without treating the peer as a new player.
        /// </summary>
        internal void InvalidateRemoteKingRuntimeSlotsAfterSavePurge(string reason)
        {
            var invalidated = 0;

            for (var slot = 0; slot < clients.Length; slot++)
            {
                var client = clients[slot];
                var head = clientHeads[slot];
                if (client == null && head == null)
                    continue;

                _pendingClientDisposeTicks.Remove(slot);

                // The GhostKing itself was already destroyed by the save purge. Avoid calling its
                // disposal path a second time. The head is a separate runtime process, so retire it
                // defensively before dropping our reference.
                clientHeads[slot] = null;
                if (head != null)
                {
                    try
                    {
                        if (!TryDisposeRuntimeProcessImmediately(head))
                            head.dispose();
                    }
                    catch
                    {
                    }
                }

                clients[slot] = null!;
                pendingClientHeadRecreate[slot] = false;
                ResetGhostHeadRuntimeState(slot);

                clientLastBodyAnims[slot] = null;
                clientLastBodyAnimQueues[slot] = null;
                clientLastBodyAnimGs[slot] = null;
                clientLastHeadAnims[slot] = null;
                clientLastDirs[slot] = 0;
                clientLastDownedOffsets[slot] = false;
                rLastX[slot] = 0;
                rLastY[slot] = 0;
                invalidated++;
            }

            if (invalidated <= 0)
                return;

            Logger.Information(
                "[NetMod][GhostRender] invalidated {Count} purged remote runtime slot(s) reason={Reason}; identity retained for snapshot rebuild",
                invalidated,
                reason);

            // Do not queue a rebuild from inside Save.save. On "Quit to menu" the save is
            // immediately followed by Game/level disposal; the old queued rebuild recreated a
            // GhostKing in that teardown window and could later crash native skin/head cleanup
            // (notably Null access .heroHeadSkin). If gameplay continues, the normal hero update
            // calls ReceiveGhostCoords on the next live frame and recreates the shell safely.
        }

        internal void DisposeClientSlot(int slot, bool clearIdentity)
        {
            if (slot < 0 || slot >= clients.Length)
                return;

            arrivalCombat[slot] = default;
            _pendingClientDisposeTicks.Remove(slot);

            var previousRemoteId = clientIds[slot];

            var head = clientHeads[slot];
            if (head != null)
            {
                head.dispose();
                clientHeads[slot] = null;
            }
            pendingClientHeadRecreate[slot] = false;
            ResetGhostHeadRuntimeState(slot);

            var client = clients[slot];
            if (client != null)
            {
                try { client.PrepareForNetworkTransition(); } catch { }
                client.destroy();
                client.dispose();
                client.disposeGfx();
            }
            clients[slot] = null!;
            clientLastBodyAnims[slot] = null;
            clientLastBodyAnimQueues[slot] = null;
            clientLastBodyAnimGs[slot] = null;
            clientLastHeadAnims[slot] = null;
            clientLastDirs[slot] = 0;
            clientLastDownedOffsets[slot] = false;
            rLastX[slot] = 0;
            rLastY[slot] = 0;

            if (_nextKingRepair != null) _nextKingRepair[slot] = 0;
            if (!clearIdentity)
                return;

            if (previousRemoteId > 0)
            {
                _remoteLastDoorMarkers.Remove(previousRemoteId);
                ClearCachedRemoteDiveSkillInfo(previousRemoteId);
            }

            clientIds[slot] = 0;
            clientLabels[slot] = null;
        }

        // Hero consumers can run before the first in-room pose creates this peer's
        // king. Keep two equipped slots in last-delivery order and one press, all
        // on the game thread. A legacy unslotted update is a single-item barrier.
        private struct ArrivalCombat
        {
            internal NetNode? Source;
            internal (int Seat, long World, long Admission) Scope;
            internal NetNode.RemoteWeaponSnapshot Older, Latest;
            internal int? PressSlot;
            internal long PressFrame, PressedAt;

            internal bool Store(NetNode net, NetNode.RemoteWeaponSnapshot item)
            {
                if (!net.TryGetRevivePeer(item.Id, out var scope, out _))
                    return false;
                if (Source != net || Scope != scope || Latest.Id != item.Id)
                    this = new ArrivalCombat { Source = net, Scope = scope };

                if (item.Slot < 0 || Latest.Slot < 0)
                    Older = default;
                else if (Latest.Slot != item.Slot)
                    Older = Latest;
                Latest = item;
                return true;
            }

            internal void Action(NetNode.RemoteAttack attack)
            {
                if (attack.Action != RemoteAttackAction.Interrupt)
                {
                    PressSlot = attack.Slot;
                    PressFrame = BootFrame;
                    PressedAt = attack.ReceivedAtTicks;
                }
                else if (attack.Slot < 0 || PressSlot < 0 || PressSlot == attack.Slot)
                    PressSlot = null;
            }
        }

        private static readonly ArrivalCombat[] arrivalCombat = new ArrivalCombat[NetNode.MaxClientSlots];

        private void ApplyArrivalCombat(int slot, GhostKing created)
        {
            var pending = arrivalCombat[slot];
            arrivalCombat[slot] = default;
            var latest = pending.Latest;
            if (latest.Id == 0 || _net is not { } net || pending.Source != net ||
                !TryGetClientIndex(net.id, latest.Id, out int index) || index != slot ||
                !net.TryGetRevivePeer(latest.Id, out var scope, out _) || pending.Scope != scope)
                return;

            var older = pending.Older;
            bool ready = older.Id == 0 ||
                TryApplyRemoteWeaponUpdate(older.Id, older.Kind, older.Slot, older.PermanentId, older.Ammo);
            ready &= TryApplyRemoteWeaponUpdate(latest.Id, latest.Kind, latest.Slot, latest.PermanentId, latest.Ammo);

            // Strictly less than one frame: the same Boot.update, including frame zero.
            if (ready && pending.PressSlot is int press && pending.PressFrame == BootFrame &&
                created.kingWeaponsManager is { } manager)
            {
                manager.queueAttack(press, net.MotionNow() - pending.PressedAt);
                net.NoteQueuedAttack(latest.Id);
                InvalidateAttackAnim(slot);
            }
        }

        internal void ReceiveGhostWeapons()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var net = _net;
            if (net == null || me == null) return;

            if (IsRemoteCombatGraceActive())
            {
                net.DeferEntryWeapons();
                return;
            }

            if (IsRemoteKingTransitionActive)
            {
                if (net.TryConsumeRemoteWeaponSnapshots(out var guardedUpdates))
                    NetNode.ReleaseConsumedList(guardedUpdates);
                return;
            }

            if (!net.TryConsumeRemoteWeaponSnapshots(out var updates) && !net.HasEntryWeapons)
                return;

            try
            {
                if (net.HasEntryWeapons)
                    net.PrependEntryWeapons(GetPresenceLevelId(), ref updates);
                var applied = 0;

                foreach (var update in updates)
                {
                    var updateStart = RuntimeHitchWatch.Start();
                    if (!TryApplyRemoteWeaponUpdate(update.Id, update.Kind, update.Slot, update.PermanentId, update.Ammo))
                        continue;
                    applied++;
                    if (perfEnabled)
                        LogGhostRuntimeStepIfSlow(
                            "ModEntry.ReceiveGhostWeapons.ApplyRemoteWeaponUpdate",
                            updateStart,
                            string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"remoteId={update.Id} slot={update.Slot} permanentId={update.PermanentId} ammo={(update.Ammo.HasValue ? update.Ammo.Value : -1)}"));
                }

                var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
                if (perfEnabled && hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
                {
                    RuntimeHitchWatch.LogSlow(
                        Logger,
                        "ModEntry.ReceiveGhostWeapons",
                        hitchMs,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"updates={updates.Count} applied={applied}"));
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(updates);
            }
        }

        private void DrainRemoteCombatQueuesAfterLevelChange()
        {
            Array.Clear(arrivalCombat);
            _ignoreRemoteCombatUntilTicks = Stopwatch.GetTimestamp()
                + (long)(Stopwatch.Frequency * 0.65);

            var net = _net;
            if (net == null)
                return;

            net.ClearEntryWeapons();
            if (net.TryConsumeRemoteWeaponSnapshots(out var weaponUpdates))
                NetNode.ReleaseConsumedList(weaponUpdates);
            if (net.TryConsumeRemoteAttacks(out var attacks))
                NetNode.ReleaseConsumedList(attacks);
        }

        internal void ReceiveGhostAttacks()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var net = _net;
            if (net == null || me == null) return;

            if (IsRemoteKingTransitionActive || IsRemoteCombatGraceActive())
            {
                if (net.TryConsumeRemoteAttacks(out var guardedAttacks))
                    NetNode.ReleaseConsumedList(guardedAttacks);
                return;
            }

            if (!net.TryConsumeRemoteAttacks(out var attacks))
                return;

            try
            {
                var localId = net.id;
                var now = net.MotionNow();
                var frozenEnded = 0; // peers whose frozen swing is over
                var frozenOpen = 0;  // of those, the ones no queued row ends yet
                var diveHandled = 0;
                var queuedAttacks = 0;
                foreach (var attack in attacks)
                {
                    var attackStart = RuntimeHitchWatch.Start();
                    // A local scene or dialog parks this queue, not the partner. Old rows still
                    // update the weapon, unless a newer INV did, but their actions are not replayed.
                    var age = now - attack.ReceivedAtTicks;
                    var over = Ghost.KingWeaponsManager.IsOver(age);
                    if (over && IsRemoteDiveAttackKind(attack.Kind))
                    {
                        diveHandled++;
                        continue;
                    }
                    if (TryHandleRemoteDiveAttack(attack, localId))
                    {
                        // The dive bridge also consumes metadata and ignored packets.
                        // Only the jumpDown replay supersedes the deferred movement.
                        if (attack.PermanentId != 0 && IsRemoteDiveAttackKind(attack.Kind) &&
                            TryGetClientIndex(localId, attack.Id, out var diveSlot) &&
                            IsShowingDive(clients[diveSlot]))
                            RetireAttackPose(diveSlot);
                        diveHandled++;
                        if (perfEnabled)
                            LogGhostRuntimeStepIfSlow(
                                "ModEntry.ReceiveGhostAttacks.Remote",
                                attackStart,
                                string.Create(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    $"remoteId={attack.Id} slot={attack.Slot} dive=1 action={attack.Action}"));
                        continue;
                    }

                    if (attack.Slot < 0 &&
                        (string.IsNullOrWhiteSpace(attack.Kind) ||
                         attack.Kind.StartsWith("__", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    if (!(over && net.IsWeaponOutdated(attack)) &&
                        !TryApplyRemoteWeaponUpdate(attack.Id, attack.Kind, attack.Slot, attack.PermanentId, attack.Ammo))
                        continue;
                    if (!TryGetClientIndex(localId, attack.Id, out var index))
                        continue;

                    var client = clients[index];
                    if (client == null)
                    {
                        if (!over) arrivalCombat[index].Action(attack);
                        continue;
                    }
                    if (client.kingWeaponsManager == null) continue;
                    var slot = attack.Slot;
                    var interrupt = attack.Action == RemoteAttackAction.Interrupt;
                    if (over)
                    {
                        // Only the swing that the scene froze is left to end, and only once:
                        // a second interrupt would put idle over the current loop.
                        if ((frozenEnded & (1 << index)) == 0 &&
                            client.kingWeaponsManager.IsEndedBy(slot, interrupt))
                        {
                            frozenEnded |= 1 << index;
                            frozenOpen |= 1 << index;
                        }
                        continue;
                    }
                    if ((frozenOpen & (1 << index)) != 0)
                    {
                        // A fresh press of the other slot switches the weapon in the same tick. An
                        // interrupt before it would show one idle tick and spend the waiting loop.
                        frozenOpen &= ~(1 << index);
                        if (!client.kingWeaponsManager.IsEndedBy(slot, interrupt)) EndFrozenSwing(index, client);
                    }
                    if (interrupt)
                    {
                        client.kingWeaponsManager.queueInterrupt(slot, age);
                    }
                    else
                    {
                        client.kingWeaponsManager.queueAttack(slot, age);
                        if (!client.kingWeaponsManager.IsAttackActive)
                            net.NoteQueuedAttack(attack.Id);
                    }

                    // Hero update precedes presence. Preserve a still-visible roll/hit
                    // through INT's forced idle. A new reaction is presented later this frame.
                    if (!interrupt ||
                        !client.kingWeaponsManager.IsAttackActive || VisibleAttackReaction(index, client) == null)
                        InvalidateAttackAnim(index);

                    queuedAttacks++;
                    if (perfEnabled)
                        LogGhostRuntimeStepIfSlow(
                            "ModEntry.ReceiveGhostAttacks.Remote",
                            attackStart,
                            string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"remoteId={attack.Id} slot={attack.Slot} dive=0 action={attack.Action} kind={attack.Kind ?? string.Empty}"));
                }
                for (int i = 0; frozenOpen != 0; i++, frozenOpen >>= 1)
                    if ((frozenOpen & 1) != 0 && clients[i] is { kingWeaponsManager: not null } stopped) EndFrozenSwing(i, stopped);

                var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
                if (perfEnabled && hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
                {
                    RuntimeHitchWatch.LogSlow(
                        Logger,
                        "ModEntry.ReceiveGhostAttacks",
                        hitchMs,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"attacks={attacks.Count} diveHandled={diveHandled} queuedAttacks={queuedAttacks}"));
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(attacks);
            }
        }

        private void EndFrozenSwing(int index, GhostKing client)
        {
            client.kingWeaponsManager.queueInterrupt(); // whichever slot is running
            if (VisibleAttackReaction(index, client) == null) InvalidateAttackAnim(index);
        }

        // Game thread only. Each slot writes its own deadline when accepting a pose
        // during an attack. A disposed manager takes its pending loop with it.
        private static readonly long[] attackPoseUntil = new long[NetNode.MaxClientSlots];
        private static readonly bool[] loopLatchedInDive = new bool[NetNode.MaxClientSlots];
        private long _lastGhostWeaponTick;
        internal static long AttackPoseNow() => _net?.MotionNow() ?? Stopwatch.GetTimestamp();

        private static bool IsShowingDive(GhostKing? client)
        {
            try { return client?.spr?.groupName?.ToString() == "jumpDown"; }
            catch (Exception ex) { Instance?.LogVisualSyncFailureOnce("animation", ex); return false; }
        }

        internal static void RetireAttackPose(int index)
        {
            if (clients[index]?.kingWeaponsManager is not { } manager) return;
            manager.PendingLoop = default;
            manager.ReleasePose();
            attackPoseUntil[index] = 0;
        }

        private string? VisibleAttackReaction(int index, GhostKing client)
        {
            // Ready can force idle even after a hit reaction has already started.
            // Never revive an old pose, a weapon animation or a group the game left.
            var name = clientLastBodyAnims[index];
            if (name == null || AttackPoseNow() > attackPoseUntil[index] ||
                IsAttackAnim(name) || ShouldLoopRemoteAnim(name)) return null;
            try { return client.spr?.groupName?.ToString() == name ? name : null; }
            catch (Exception ex) { LogVisualSyncFailureOnce("animation", ex); return null; }
        }

        private static void FaceChainedAttack(GhostKing client)
        {
            for (int i = 0; i < clients.Length; i++)
                if (ReferenceEquals(clients[i], client))
                {
                    FaceWeapon(i, client, false);
                    return;
                }
        }

        private static void FaceWeapon(int slot, GhostKing client, bool active)
        {
            if (_net?.GetAttackFacing(clientIds[slot], active) is not int dir || clientLastDirs[slot] == dir) return;
            client.dir = dir;
            FaceSwingFx(client, dir);
            // Presence still needs to update the head on this change.
            InvalidatePresentedDir(slot);
        }

        // Weapon.dynOnFxFrame attaches the effect to the borrowed hero.spr.
        // Turn its existing children before fixedUpdate, even if spriteUpdate
        // already ran. Preserve the native scale without replaying the swing.
        private static void FaceSwingFx(GhostKing client, int dir)
        {
            if (dir == 0 || client.spr is not { } sprite) return;
            double scale = sprite.scaleX;
            if (scale * dir >= 0) return;
            sprite.scaleX = -scale;
            sprite.posChanged = true;
        }

        private void UpdateGhostWeapons()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var now = AttackPoseNow();
            var gap = now - _lastGhostWeaponTick;
            _lastGhostWeaponTick = now;
            var activeManagers = 0;
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client?.kingWeaponsManager == null) continue;
                activeManagers++;
                var managerStart = RuntimeHitchWatch.Start();
                var manager = client.kingWeaponsManager;
                // DialogPresence can latch a TCP edge while the swing is frozen.
                // Exclude long gaps only for loops, and never credit time before the
                // newest edge. A dive that took over during the gap wins over old edges.
                if (manager.PendingLoop.Name != null && gap > Stopwatch.Frequency / 10)
                {
                    if (!loopLatchedInDive[i] && IsShowingDive(client))
                        RetireAttackPose(i);
                    else
                        attackPoseUntil[i] = Math.Min(now + Stopwatch.Frequency, attackPoseUntil[i] + gap);
                }
                var shot = manager.IsAttackActive && manager.PendingLoop.Name == null
                    ? VisibleAttackReaction(i, client) : null;
                bool queued = manager.HasQueuedPress, attacking = manager.IsAttackActive;
                manager.BeforePrepare = queued && manager.IsAttackActive ? FaceChainedAttack : null;
                // A hold pulse is not a new press. Let the shield follow the body
                // cursor, including while its original turn sample is still ahead.
                if (manager.IsMeleeSwingActive || (queued && !manager.IsShieldActive))
                    FaceWeapon(i, client, manager.IsMeleeSwingActive);
                manager.update();
                // Every exit (including rebuild, visual-only and quarantine) returns here.
                // Wait through chained attacks, then apply after any vanilla idle restore.
                var loop = manager.PendingLoop;
                if (loop.Name != null && now > attackPoseUntil[i])
                    manager.PendingLoop = loop = default;
                // An interrupt can leave a press for the next tick. That action ends in idle as well,
                // so show the loop now and keep it for that end.
                bool keep = loop.Name != null && manager.HasQueuedPress;
                if (!manager.IsAttackActive && !manager.IsPoseHeld && (keep ? attacking : loop.Name != null || shot != null))
                {
                    manager.PendingLoop = default;
                    try
                    {
                        if (loop.Name != null)
                            ApplyGhostBodyAnim(i, client, loop.Name, loop.Queue, loop.G);
                        else if (client.spr?.groupName?.ToString() == "idle")
                            PlayGhostAnim(client, shot!, null, clientLastBodyAnimGs[i]);
                        MarkGhostHeadDirty(i, immediate: true);
                    }
                    catch (Exception ex) { LogVisualSyncFailureOnce("animation", ex); }
                    if (keep) manager.PendingLoop = loop;
                }
                if (perfEnabled)
                    LogGhostRuntimeStepIfSlow(
                        "ModEntry.UpdateGhostWeapons.Manager",
                        managerStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"slot={i} remoteId={clientIds[i]} shield={(client.kingWeaponsManager.IsShieldActive ? 1 : 0)}"));
            }

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if (perfEnabled && hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Logger,
                    "ModEntry.UpdateGhostWeapons",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"activeManagers={activeManagers} clients={clients.Length}"));
            }
        }

        private static int CountPendingClientHeadRecreate()
        {
            var count = 0;
            for (int i = 0; i < pendingClientHeadRecreate.Length; i++)
            {
                if (pendingClientHeadRecreate[i])
                    count++;
            }

            return count;
        }

        private void LogGhostRuntimeStepIfSlow(string key, long stepStart, string? details)
        {
            var stepMs = RuntimeHitchWatch.GetElapsedMilliseconds(stepStart);
            if (stepMs < RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                return;

            RuntimeHitchWatch.LogSlow(Logger, key, stepMs, details);
        }

        private static void InvalidateAttackAnim(int index)
        {
            // ATK and shield pulses change the sprite outside ANIM. Keep any pending loop.
            clientLastBodyAnims[index] = null;
            clientLastBodyAnimQueues[index] = null;
            clientLastBodyAnimGs[index] = null;
        }

        internal static bool IsRemoteLoop(string anim) => ShouldLoopRemoteAnim(anim);

        private static bool ShouldPlayGhostBodyAnim(int index, Ghost.KingWeaponsManager? manager, string anim, int? queue, bool? g)
        {
            // Filter before touching either the pending loop or the last displayed name.
            if (Ghost.KingWeaponSupport.IsUnsafeRemoteGhostAnimation(anim) ||
                anim.IndexOf("hold", StringComparison.OrdinalIgnoreCase) >= 0 ||
                anim.IndexOf("shield", StringComparison.OrdinalIgnoreCase) >= 0 ||
                anim.IndexOf("parry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                anim.IndexOf("block", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (!ShouldLoopRemoteAnim(anim)) return true;
            if (manager?.Defers(anim) == true)
            {
                // A late Steam refresh and a real post-attack TCP edge can look identical.
                manager.PendingLoop = (anim, queue, g);
                manager.PendingAt = manager.OfferedAt;
                // A loop received after jumpDown is newer than that replay, even
                // if the next weapon tick arrives several seconds later.
                loopLatchedInDive[index] = IsShowingDive(clients[index]);
                attackPoseUntil[index] = AttackPoseNow() + Stopwatch.Frequency;
                AnimCounters.GuardSkips.Add();
                return false;
            }
            return clientLastBodyAnims[index] != anim || clientLastBodyAnimQueues[index] != queue ||
                   clientLastBodyAnimGs[index] != g || clients[index]?.spr?.groupName?.ToString() != anim;
        }

        private void ApplyGhostBodyAnim(int index, GhostKing client, string anim, int? queue, bool? g)
        {
            if (client?.spr?._animManager == null) return;
            PlayGhostAnim(client, anim, queue, g);
            // Loops are deferred by ShouldPlayGhostBodyAnim. Only a successfully
            // displayed one-shot can supersede them while the attack is active.
            // Between two attacks any displayed pose replaces a loop kept for the second.
            if (client.kingWeaponsManager is { } manager)
            {
                manager.PendingLoop = default;
                manager.ReleasePose();
                if (manager.IsAttackActive) attackPoseUntil[index] = AttackPoseNow() + Stopwatch.Frequency;
            }
            clientLastBodyAnims[index] = anim;
            clientLastBodyAnimQueues[index] = queue;
            clientLastBodyAnimGs[index] = g;
        }

        private void PlayGhostAnim(GhostKing client, string anim, int? queueAnim, bool? g)
        {
            var shieldActive = client.kingWeaponsManager != null && client.kingWeaponsManager.IsShieldActive;
            var loop = ShouldLoopRemoteAnim(anim);
            if (shieldActive && loop)
            {
                return;
            }

            var animManager = client.spr._animManager;
            if (loop)
            {
                var current = client.spr.groupName;
                if (current != null && string.Equals(current.ToString(), anim, StringComparison.Ordinal))
                    return;
                if (!shieldActive)
                {
                    client.removeAllAffects(96);
                    client.removeAllAffects(98);
                    client.removeAllAffects(99);
                }
                animManager.play(anim.AsHaxeString(), null, null).loop(null);
                return;
            }
            animManager.play(anim.AsHaxeString(), queueAnim, g).stopOnLastFrame(Ref<bool>.Null);
        }

        private static bool ShouldLoopRemoteAnim(string anim)
        {
            if(string.IsNullOrWhiteSpace(anim)) return false;
            var a = anim.Trim();

            // Don't ever force-loop weapon/hold-ish states; those should be driven by weapon replication.
            if(IsAttackAnim(a)) return false;
            if(a.IndexOf("guard", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if(a.IndexOf("defend", StringComparison.OrdinalIgnoreCase) >= 0) return false;

            if (a.StartsWith("idle", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("run", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("walk", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.IndexOf("move", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("jump", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("fall", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("land", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("climb", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("ladder", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("crouch", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("volte", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("remain", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            return false;
        }

        private bool PlayGhostHeadAnim(GhostKing client, string anim)
        {
            var animManager = client?.head?.customHeadSpr?._animManager;
            if (animManager == null || string.IsNullOrWhiteSpace(anim)) return false;
            var playing = animManager.play(anim.AsHaxeString(), null, null);
            if (playing == null) return false;
            playing.loop(null);
            animManager.genSpeed = 0.4;
            return true;
        }

        private string? _lastHeadAnimSent;
        private long _animRefreshDue, _headRefreshDue;
        private bool _firstAnimRefresh, _advertiseHeroLoop;
        private NetNode? _animNet;
        private (IntPtr Level, int Id, int Peers, int Revisions, bool Open) _animScope;

        private void ResetHeroAnim()
        {
            // Weapon preparation invalidates the body only. The head can stay
            // unchanged through repeated swings, including after a lost HEADANIM.
            _lastAnimSent = null;
            _lastAnimQueueSent = null;
            _lastAnimGSent = null;
            _animRefreshDue = 0;
            _firstAnimRefresh = _advertiseHeroLoop = false;
        }

        private void ResetHeroHeadAnim()
        {
            _lastHeadAnimSent = null;
            _headRefreshDue = 0;
        }

        private void CheckAnimScope(NetNode net)
        {
            // A socket can exist before ID / HELLO completes. A seat can also be
            // replaced between frames with no change in the completed peer count.
            int revisions = 0;
            for (int id = 1; id <= NetNode.MaxClientSlots + 1; id++)
                revisions += net.SeatRevision(id);
            // PAIR can admit gameplay after HELLO. Earlier sends are lobby-filtered.
            var scope = (Level: me?._level?.HashlinkPointer ?? IntPtr.Zero, Id: net.id,
                         Peers: NetNode.ConnectedClientCount, Revisions: revisions, Open: net.PairWorldOpen);
            bool peersChanged = !ReferenceEquals(_animNet, net) || _animScope.Id != scope.Id ||
                                _animScope.Peers != scope.Peers || _animScope.Revisions != scope.Revisions ||
                                _animScope.Open != scope.Open;
            if (!peersChanged && _animScope.Level == scope.Level) return;
            ResetHeroAnim();
            // A head play can observe the join before the next coordinate tick.
            // Read the live body on that tick unless a real edge has already gone out.
            bool steam = net.ReadTransportSnapshot().Kind == Network.NetTransportKind.Steam;
            _advertiseHeroLoop = peersChanged && scope.Open && steam;
            if (!steam || _animScope.Level != scope.Level)
                ResetHeroHeadAnim();
            else if (_lastHeadAnimSent != null)
                _headRefreshDue = scope.Open ? net.MotionNow() : 0;
            _animScope = scope;
            _animNet = net;
        }

        private static bool CanReaffirmHeroAnim(string anim) =>
            // Exact names only. For example, walkOut is a transition.
            (anim.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
             anim.Equals("run", StringComparison.OrdinalIgnoreCase) ||
             anim.Equals("walk", StringComparison.OrdinalIgnoreCase)) && !IsAttackAnim(anim);

        private void MaybeReaffirmHeroAnim()
        {
            var net = _net;
            if (net == null || _netRole == NetRole.None || _localFakeDead || Ghost.KingWeaponSupport.IsInKingContext)
                return;
            try
            {
                CheckAnimScope(net);
                if (!_advertiseHeroLoop && _animRefreshDue == 0 && _headRefreshDue == 0) return;
                long now = net.MotionNow();
                if (now <= _visualOnlyWeaponAnimUntilTicks) return;
                // Custom heads can stay unchanged through non-loop body animations.
                if (_headRefreshDue != 0 && now >= _headRefreshDue && _lastHeadAnimSent != null)
                {
                    net.SendHeadAnim(_lastHeadAnimSent);
                    _headRefreshDue = now + 300 * Stopwatch.Frequency / 1000;
                    AnimCounters.Resends.Add();
                }
                if (_advertiseHeroLoop)
                {
                    _advertiseHeroLoop = false;
                    if (me?.spr?.groupName?.ToString() is { } current && CanReaffirmHeroAnim(current))
                    {
                        SendHeroAnim(current, null, null);
                        AnimCounters.Resends.Add();
                    }
                    return;
                }
                if (_animRefreshDue == 0 || now < _animRefreshDue || _lastAnimSent == null) return;
                if (!string.Equals(me?.spr?.groupName?.ToString(), _lastAnimSent, StringComparison.Ordinal)) return;
                SendHeroAnim(_lastAnimSent, _lastAnimQueueSent, _lastAnimGSent, force: true);
                AnimCounters.Resends.Add();
                // Anchor the second deadline to the edge. Never burst to catch up a missed slot.
                long second = _animRefreshDue + 33 * Stopwatch.Frequency / 1000;
                _animRefreshDue = _firstAnimRefresh && now < second ? second : now + 300 * Stopwatch.Frequency / 1000;
                _firstAnimRefresh = false;
            }
            catch (Exception ex) { LogVisualSyncFailureOnce("animation", ex); }
        }

        private void SendHeroAnim(string anim, int? queueAnim, bool? g, bool force = false)
        {
            if (_netRole == NetRole.None) return;
            var net = _net;
            if (net == null || string.IsNullOrWhiteSpace(anim)) return;
            if (!force) CheckAnimScope(net);
            if (!force &&
                string.Equals(_lastAnimSent, anim, StringComparison.Ordinal) &&
                _lastAnimQueueSent == queueAnim &&
                _lastAnimGSent == g)
            {
                AnimCounters.DedupSkips.Add();
                return;
            }

            net.SendAnim(anim, queueAnim, g);
            if (force) return;
            _advertiseHeroLoop = false;
            _lastAnimSent = anim;
            _lastAnimQueueSent = queueAnim;
            _lastAnimGSent = g;
            _firstAnimRefresh = CanReaffirmHeroAnim(anim) &&
                net.ReadTransportSnapshot().Kind == Network.NetTransportKind.Steam;
            _animRefreshDue = _firstAnimRefresh ? net.MotionNow() + 33 * Stopwatch.Frequency / 1000 : 0;
        }


        private void SendHeadAnim(string anim)
        {
            if (_netRole == NetRole.None) return;
            var net = _net;
            if (net == null || string.IsNullOrWhiteSpace(anim)) return;
            CheckAnimScope(net);
            if (string.Equals(_lastHeadAnimSent, anim, StringComparison.Ordinal))
            {
                AnimCounters.DedupSkips.Add();
                return;
            }
            net.SendHeadAnim(anim);
            _lastHeadAnimSent = anim;
            _headRefreshDue = net.ReadTransportSnapshot().Kind == Network.NetTransportKind.Steam
                ? net.MotionNow() + 300 * Stopwatch.Frequency / 1000 : 0;
        }

        private void SendEquippedWeapons(Inventory inv)
        {
            if (_netRole == NetRole.None || inv == null) return;
            var w0 = inv.getEquippedWeaponOn(0);
            if (w0 != null)
                SendInventoryWeapon(w0, 0);
            var w1 = inv.getEquippedWeaponOn(1);
            if (w1 != null)
                SendInventoryWeapon(w1, 1);
        }

        private void SendInventoryWeapon(InventItem item, int slot)
        {
            if (_netRole == NetRole.None) return;
            if (item == null) return;
            if (!TryGetWeaponKindId(item, out var kindId)) return;
            var net = _net;
            if (net == null || string.IsNullOrWhiteSpace(kindId)) return;
            net.SendInventoryWeapon(kindId!, slot, item.permanentId, GetWeaponAmmoForSync(item));
        }

        private static bool TryGetWeaponKindId(InventItem item, out string? kindId)
        {
            kindId = null;
            if (item == null) return false;
            var kind = item.kind;
            if (kind is InventItemKind.Weapon w)
            {
                kindId = w.Param0?.ToString();
                return !string.IsNullOrWhiteSpace(kindId);
            }
            return false;
        }

        private static int? GetWeaponAmmoForSync(InventItem? item)
        {
            if(item == null)
                return null;

            var maxAmmo = item.getMaxAmmo();
            if(maxAmmo <= 0)
                return null;

            var ammo = item.ammo;
            if(ammo < 0) ammo = 0;
            if(ammo > maxAmmo) ammo = maxAmmo;
            return ammo;
        }

        private static int GetWeaponSlot(Inventory inv, InventItem item)
        {
            if (inv == null || item == null) return -1;
            var id = item.permanentId;
            var w0 = inv.getEquippedWeaponOn(0);
            var w1 = inv.getEquippedWeaponOn(1);
            // Every weapon that a run starts with has the number -1.
            if (w1 != null && w1.HashlinkPointer == item.HashlinkPointer) return 1;
            if (w0 != null && w0.permanentId == id) return 0;
            if (w1 != null && w1.permanentId == id) return 1;
            return item.posID;
        }

        private bool IsLocalInventory(Inventory self)
        {
            return me != null && self != null && ReferenceEquals(self, me.inventory);
        }

        internal bool TryApplyRemoteWeaponUpdate(int remoteId, string? kindId, int slot, int permanentId, int? ammo = null)
        {
            if (string.IsNullOrWhiteSpace(kindId) || kindId.Length > 160 ||
                slot < -1 || slot > 1 || permanentId < 0)
                return false;

            try
            {
                if (_net is not { } net || !TryGetClientIndex(net.id, remoteId, out var index))
                    return false;
                if (clients[index] == null)
                    return arrivalCombat[index].Store(net, new(remoteId, kindId, slot, permanentId, ammo));

                ApplyRemoteWeaponUpdate(remoteId, kindId, slot, permanentId, ammo);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning(
                    ex,
                    "[NetMod][RemoteWeaponGuard] ignored invalid/unsafe remote weapon update remoteId={RemoteId} slot={Slot} kind={Kind}",
                    remoteId,
                    slot,
                    kindId ?? string.Empty);
                return false;
            }
        }

        internal void ApplyRemoteWeaponUpdate(int remoteId, string? kindId, int slot, int permanentId, int? ammo = null)
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            if (string.IsNullOrWhiteSpace(kindId)) return;
            if (slot < -1 || slot > 1 || permanentId < 0) return;
            var net = _net;
            var localId = net?.id ?? 0;
            if (!TryGetClientIndex(localId, remoteId, out var index))
                return;

            var client = clients[index];
            if (client?.inventory == null) return;

            var cleaned = kindId.Replace("|", "/").Trim();
            if (cleaned.Length == 0 || cleaned.Length > 160) return;

            var inv = client.inventory;
            // An item can keep its number and change its kind (Club, ClubBroken).
            int number = permanentId != 0 ? Ghost.KingWeaponSupport.AvatarItemNumber(permanentId) : 0;
            var existing = number != 0 ? inv.getByPermanentId(number) : null;
            if (!IsWeaponKindMatch(existing, cleaned)) existing = null;
            var currentSlotItem = slot >= 0 ? inv.getEquippedWeaponOn(slot) : null;
            if (slot >= 0 && IsRemoteWeaponStateMatch(currentSlotItem, cleaned, number, ammo))
                return;

            if(existing == null && permanentId == 0)
            {
                if(IsWeaponKindMatch(currentSlotItem, cleaned))
                    existing = currentSlotItem;
                else if (slot < 0)
                {
                    var w0 = inv.getEquippedWeaponOn(0);
                    if(IsWeaponKindMatch(w0, cleaned))
                        existing = w0;
                    else
                    {
                        var w1 = inv.getEquippedWeaponOn(1);
                        if(IsWeaponKindMatch(w1, cleaned))
                            existing = w1;
                    }
                }
            }

            if (existing == null)
            {
                var newItem = new InventItem(new InventItemKind.Weapon(cleaned.AsHaxeString()));
                // The constructor takes a number from this seat's own counter. The partner's counter runs level with
                // it, so his next weapon could carry that number and this item would stand in for it.
                newItem.permanentId = number != 0 ? number : -3 - slot;
                if (slot >= 0)
                    newItem.posID = slot;
                _inventorySyncGuard = true;
                try
                {
                    if(currentSlotItem != null)
                        currentSlotItem.posID = -1;
                    inv.add(newItem);
                }
                finally
                {
                    _inventorySyncGuard = false;
                }
                existing = newItem;
            }
            else if(currentSlotItem != null &&
                    !ReferenceEquals(currentSlotItem, existing) &&
                    (currentSlotItem.permanentId == 0 ||
                     existing.permanentId == 0 ||
                     currentSlotItem.permanentId != existing.permanentId))
            {
                currentSlotItem.posID = -1;
            }

            if (slot >= 0)
                existing.posID = slot;

            var needsEquip = slot < 0 || !ReferenceEquals(currentSlotItem, existing);
            var needsAmmoUpdate = !DoesWeaponAmmoMatch(existing, ammo);
            if (!needsEquip && !needsAmmoUpdate)
                return;

            _inventorySyncGuard = true;
            try
            {
                if (needsEquip)
                    inv.equip(existing);
                if (needsAmmoUpdate)
                    ApplyRemoteWeaponAmmo(existing, ammo);
            }
            finally
            {
                _inventorySyncGuard = false;
            }

            // Detached ghost inventories are long-lived. Remove the item that was replaced in this
            // slot once it is no longer equipped anywhere, otherwise every weapon swap leaks another
            // InventItem into the ghost inventory for the rest of the run.
            TryRemoveSupersededRemoteWeapon(inv, currentSlotItem, existing);

            if (perfEnabled)
                LogGhostRuntimeStepIfSlow(
                    "ModEntry.ApplyRemoteWeaponUpdate",
                    hitchStart,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"remoteId={remoteId} slot={slot} permanentId={permanentId} ammo={(ammo.HasValue ? ammo.Value : -1)} kind={cleaned}"));
        }

        private static void TryRemoveSupersededRemoteWeapon(Inventory inv, InventItem? superseded, InventItem replacement)
        {
            if(inv == null || superseded == null || replacement == null || ReferenceEquals(superseded, replacement))
                return;

            try
            {
                if(ReferenceEquals(inv.getEquippedWeaponOn(0), superseded) ||
                   ReferenceEquals(inv.getEquippedWeaponOn(1), superseded))
                    return;

                inv.remove(superseded);
            }
            catch
            {
                // Cosmetic ghost cleanup must never affect the run.
            }
        }

        private void DisposeCoopGhostRuntime()
        {
            try
            {
                ResetFakeDeathState(unlockLocalHero: false, sendNetworkUpState: false);
            }
            catch
            {
            }

            for (int i = 0; i < clients.Length; i++)
            {
                try
                {
                    DisposeClientSlot(i, clearIdentity: true);
                }
                catch
                {
                }
            }

            ClearCoopGhostRuntimeRefs();
        }

        private void ClearCoopGhostRuntimeRefs()
        {
            _net?.ClearEntryWeapons();
            Array.Clear(arrivalCombat);
            _localTeleport = default;
            s_entryTiming?.Write();
            ResetHeroAnim();
            ResetHeroHeadAnim();
            _animNet = null;
            var ghost = _ghost;
            _ghost = null!;
            _ghostOwnerHero = null;
            _ghostOwnerGame = null;
            _ghostBootstrapNet = null;
            _ = ghost;
        }

        internal void DisposeCoopGhostRuntimeForWorldTeardown(dc.pr.Game? disposingGame = null)
        {
            _ = disposingGame;

            try
            {
                ResetFakeDeathState(unlockLocalHero: false, sendNetworkUpState: false);
            }
            catch
            {
            }

            // A world teardown (restart / exit) must NOT use the triple-dispose path of
            // DisposeClientSlot (destroy+dispose+disposeGfx): it can leave a destroyed remote
            // GhostKing in the level's process tree, and the next frame's Process._dispose then
            // crashes on a null controller.manualLock. Use the same disposeImmediately-based path
            // the sub-level transition guard relies on.
            for (int i = 0; i < clients.Length; i++)
            {
                try
                {
                    DisposeClientSlotForSubLevelTransition(i, clearIdentity: true);
                }
                catch
                {
                }
            }

            ClearCoopGhostRuntimeRefs();
        }

        internal void HandleNetworkDisconnectGhostCleanup(NetRole role)
        {
            if (role == NetRole.Host)
            {
                var activeRemoteIds = new HashSet<int>();
                try { _net?.CopyRemoteUserIdsTo(activeRemoteIds, includePrimary: true); } catch { }
                _net?.ClearEntryWeapons(activeRemoteIds);
                // Finish snapshots the remaining slots after the guard releases.
                if (activeRemoteIds.Count == 0)
                    s_entryTiming?.Write();

                for (int i = 0; i < clientIds.Length; i++)
                {
                    // A first pose may not have populated clientIds yet.
                    if (!activeRemoteIds.Contains(arrivalCombat[i].Latest.Id))
                        arrivalCombat[i] = default;
                    var remoteId = clientIds[i];
                    if (remoteId <= 0 || activeRemoteIds.Contains(remoteId))
                        continue;

                    s_entryTiming?.Departed(i);
                    try
                    {
                        // Phase 17: this client is gone from the network session. Purge its mob
                        // interest so it can never keep mobs "interested" (stale userIds otherwise
                        // kept the mob-sync Phase 16 relevance gate open until the next level reset).
                        global::DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.RemoveHostClientInterestForUser(remoteId);
                    }
                    catch
                    {
                    }

                    try
                    {
                        DisposeClientSlot(i, clearIdentity: true);
                    }
                    catch
                    {
                    }
                }

                return;
            }

            DisposeCoopGhostRuntime();
        }

        private static void ApplyRemoteWeaponAmmo(InventItem item, int? ammo)
        {
            if(item == null || !ammo.HasValue)
                return;

            var maxAmmo = item.getMaxAmmo();
            if(maxAmmo <= 0)
                return;

            var value = ammo.Value;
            if(value < 0) value = 0;
            if(value > maxAmmo) value = maxAmmo;
            item.ammo = value;
        }

        private static bool DoesWeaponAmmoMatch(InventItem? item, int? ammo)
        {
            if (item == null || !ammo.HasValue)
                return true;

            var maxAmmo = item.getMaxAmmo();
            if (maxAmmo <= 0)
                return true;

            var expected = ammo.Value;
            if (expected < 0)
                expected = 0;
            if (expected > maxAmmo)
                expected = maxAmmo;
            return item.ammo == expected;
        }

        private static bool IsRemoteWeaponStateMatch(InventItem? item, string expectedKindId, int expectedPermanentId, int? ammo)
        {
            if(item == null || !IsWeaponKindMatch(item, expectedKindId))
                return false;
            if(expectedPermanentId != 0 && item.permanentId != expectedPermanentId)
                return false;
            return DoesWeaponAmmoMatch(item, ammo);
        }

        private static bool IsWeaponKindMatch(InventItem? item, string expectedKindId)
        {
            if(item == null || string.IsNullOrWhiteSpace(expectedKindId))
                return false;
            if(!TryGetWeaponKindId(item, out var itemKindId) || string.IsNullOrWhiteSpace(itemKindId))
                return false;
            return string.Equals(itemKindId, expectedKindId, StringComparison.Ordinal);
        }

        private void ResetLocalSkinSendCache()
        {
            _lastSentHeroSkin = null;
            _lastSentHeroHeadSkin = null;
        }

        private void ResetDoorMarkerState()
        {
            _lastDoorMarkerLevelId = string.Empty;
            _lastDoorMarkerToken = int.MinValue;
            _localLastDoorMarkerLevelId = string.Empty;
            _localLastDoorMarkerToken = int.MinValue;
            _remoteLastDoorMarkers.Clear();
            _pendingClientDisposeTicks.Clear();
        }

        private void ResetNetworkState()
        {
            _net?.ClearEntryWeapons();
            Array.Clear(arrivalCombat);
            _localTeleport = default;
            s_entryTiming?.Write();
            SetClientLevelReadAheadHooks(false);
            GameDataSync.ResetTransientNetworkState();
            global::DeadCellsMultiplayerMod.AdvancedCoop.CoopAdvancedHardening.ResetSessionState();
            try { global::DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ClearTrackingForLevelChange(); } catch { }
            ResetFakeDeathState(unlockLocalHero: true, sendNetworkUpState: false);
            ResetLocalSkinSendCache();
            ResetDoorMarkerState();
            _lastSentDiveInfoPayload = string.Empty;
            _remoteDiveInfoPayloadById.Clear();
            _lastLocalDiveStartSendTicks = 0;
            _lastLocalDiveLandSendTicks = 0;
            _lastDiveInfoScanTicks = 0;
        }
    }
}
