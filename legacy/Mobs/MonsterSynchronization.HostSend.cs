using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Mobs.Levelinit;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {
        private static bool IsMobOnScreenForSync(Mob mob)
        {
            if (mob == null)
                return false;

            var hasVisibility = TryGetMobVisibilityState(mob, out var isOnScreen, out _, out _);
            if (hasVisibility && isOnScreen)
                return true;

            if (IsHost(LobbySession.NetRef) && TryGetMobSyncId(mob, out var mobSyncId) && mobSyncId >= 0 &&
                IsMobClientVisibleForSync(mobSyncId))
                return true;

            return false;
        }

        /// <summary>
        /// When a mob is off-screen we still must push state for HP changes and death (host → clients).
        /// </summary>
        private static bool IsMobClientVisibleForSync(int mobSyncId)
        {
            if (mobSyncId < 0)
                return false;

            lock (Sync)
            {
                return hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var users) &&
                       users != null &&
                       users.Count > 0;
            }
        }

        /// <summary>
        /// Client → host affect payloads must still send when HP/death matters while off-screen.
        /// </summary>
        private static void SetHostClientInterestLocked(int mobSyncId, int userId, bool isInterested)
        {
            if (mobSyncId < 0 || userId <= 0)
                return;

            if (!isInterested)
            {
                if (!hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var existing))
                    return;

                existing.Remove(userId);
                if (existing.Count <= 0)
                {
                    hostClientInterestUsersBySyncId.Remove(mobSyncId);

                    // Phase 16: the last interested client just left this mob, so it is now eligible
                    // for the relevance-before-observation fast-path skip. Drop the observed and
                    // last-sent caches carried over from the old interest window: their payload
                    // strings were built against a possibly-changed mob and would be reused as-is by
                    // TryBuildHostMobDeltaSnapshot on a later re-interest ForceState, which would
                    // send stale type/state/animation data. Removing them forces the next
                    // observation (or ForceState build) to reconstruct a fresh authoritative payload.
                    hostObservedMobStatesBySyncId.Remove(mobSyncId);
                    hostLastSentMobStatesBySyncId.Remove(mobSyncId);
                    hostAnimRepeatsBySyncId.Remove(mobSyncId);
                }
                return;
            }

            if (!hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var users) || users == null)
            {
                users = new HashSet<int>();
                hostClientInterestUsersBySyncId[mobSyncId] = users;
            }

            users.Add(userId);
        }

        private static void ClearHostClientInterestLocked()
        {
            foreach (var users in hostClientInterestUsersBySyncId.Values)
                users?.Clear();

            hostClientInterestUsersBySyncId.Clear();
        }

        private static readonly List<int> s_hostInterestPurgeSyncIdsScratch = new();

        /// <summary>
        /// Phase 17: purge every interest entry owned by a single client. Called from the host
        /// disconnect funnel (HandleNetworkDisconnectGhostCleanup) so a disconnected client can
        /// never keep mobs "interested" — stale userIds otherwise held the Phase 16 relevance gate
        /// open and kept the host observing/sending for mobs nobody is looking at, until the next
        /// level reset.
        /// </summary>
        internal static void RemoveHostClientInterestForUser(int userId)
        {
            if (userId <= 0)
                return;

            lock (Sync)
            {
                // A reconnect can replace a peer without changing the count, even
                // when the old peer had only combat targets and no DRAW membership.
                StateBatchBudget.HostScope.LastFull = double.NegativeInfinity;
                if (hostClientInterestUsersBySyncId.Count == 0)
                    return;

                s_hostInterestPurgeSyncIdsScratch.Clear();
                foreach (var pair in hostClientInterestUsersBySyncId)
                {
                    var users = pair.Value;
                    if (users == null)
                        continue;
                    users.Remove(userId);
                    if (users.Count == 0)
                        s_hostInterestPurgeSyncIdsScratch.Add(pair.Key);
                }

                if (s_hostInterestPurgeSyncIdsScratch.Count == 0)
                    return;

                for (var i = 0; i < s_hostInterestPurgeSyncIdsScratch.Count; i++)
                {
                    var syncId = s_hostInterestPurgeSyncIdsScratch[i];
                    hostClientInterestUsersBySyncId.Remove(syncId);
                    // Phase 16 invariant: the last interested client left, so drop the observed and
                    // last-sent caches. A later re-interest ForceState then rebuilds a fresh
                    // authoritative payload instead of reusing one built for the old client.
                    hostObservedMobStatesBySyncId.Remove(syncId);
                    hostLastSentMobStatesBySyncId.Remove(syncId);
                    hostAnimRepeatsBySyncId.Remove(syncId);
                }

                s_hostInterestPurgeSyncIdsScratch.Clear();
            }
        }

        private static void TryRecoverClientSyncMobLifeAfterLocalDamage(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net) || ClientDeathAuthorized(mob) || !IsSyncMob(mob))
                return;

            if (mob is dc.en.mob.AmazonBase servant && !servant.inBossRoom()) return;
            if (mob is dc.en.mob.boss.giant.Eye || BossSyncHelpers.IsBossMob(mob))
            {
                // Client hits are damage intents. Let native onDamage produce local hit feedback,
                // then restore the last host-owned life immediately so client-only threshold and
                // phase transitions cannot start a second boss timeline before the host responds.
                var authoritativeLife = GetClientAuthoritativeLifeFallback(mob, fallbackLife);
                try
                {
                    if (!mob.destroyed)
                        mob.life = authoritativeLife;
                }
                catch
                {
                }
                return;
            }

            try
            {
                if (mob.life <= 0)
                    mob.life = DisplayedClientLife(mob, fallbackLife);
            }
            catch
            {
            }
        }

        private static void TryApplyHostClientVisibilityInterest(Mob mob)
        {
            if (mob == null)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                return;

            if (!IsMobClientVisibleForSync(syncId))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        private static void PromoteMobToSyncVisibleState(Mob mob)
        {
            if (mob == null)
                return;

            try
            {
                var wasOutOfGame = mob.isOutOfGame;
                mob.isOnScreen = true;
                if (mob.onScreenRecent < HostEngagement.AwakeFrames)
                    mob.onScreenRecent = HostEngagement.AwakeFrames;
                mob.isOutOfGame = false;
                mob.lastOutOfGame = false;
                if (wasOutOfGame)
                    mob.onOutOfGameChange();
            }
            catch
            {
            }
        }

        internal static bool TryBuildHostMobDeltaSnapshot(
            Mob mob,
            int mobSyncId,
            bool forceFullState,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot,
            HostMobSyncPriority? priorityHint = null,
            string? prebuiltAnimPayload = null)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null)
                return false;

            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var life = mob.life;
            var maxLife = mob.maxLife;
            var animPayload = string.Empty;
            var mobType = string.Empty;
            var statePayload = string.Empty;
            HostMobObservedState observed = default;
            var hasObserved = false;
            var payloadDirty = false;
            HostMobSentState previous;
            var hadPrevious = false;
            var ft = GetCurrentFrame(mob);
            double dx = 0.0, dy = 0.0;
            try { dx = mob.dx + mob.bdx; dy = mob.dy + mob.bdy; } catch { }

            lock (Sync)
            {
                hasObserved = hostObservedMobStatesBySyncId.TryGetValue(mobSyncId, out observed);
                payloadDirty = hostStatePayloadDirtySyncIds.Contains(mobSyncId);
                hadPrevious = hostLastSentMobStatesBySyncId.TryGetValue(mobSyncId, out previous);
            }

            var sameOwner = hasObserved && ReferenceEquals(observed.MobRef, mob);
            var useObservation = sameOwner && !payloadDirty;
            animPayload = prebuiltAnimPayload ?? (useObservation ? observed.AnimPayload : BuildAnimPayload(mob));
            var teleportDiscontinuity = hadPrevious &&
                ShouldTreatMobMoveAsTeleport(previous.X, previous.Y, x, y, animPayload);
            // Observation reuses type across frames. A reliable repair must also
            // detect a transformation of the same actor, including on a dirty warp.
            var refresh = forceFullState || teleportDiscontinuity || !useObservation;
            mobType = refresh ? BuildMobStateTypeSignature(mob) : observed.MobType;
            statePayload = refresh ? BuildHostMobStatePayload(mob) : observed.StatePayload;

            var resolvedPriority = priorityHint ?? GetHostMobSyncPriority(mob);
            var positionEpsilon = GetHostStatePositionEpsilon(resolvedPriority);
            var lifeChanged = !hadPrevious || previous.Life != life || previous.MaxLife != maxLife;
            var typeChanged = !hadPrevious || !string.Equals(previous.Type, mobType, StringComparison.Ordinal);
            var payloadChanged = typeChanged ||
                                 !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal);
            var animChanged = !hadPrevious ||
                              !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);
            var positionChanged = !hadPrevious ||
                                  !IsApproximatelyEqual(previous.X, x, positionEpsilon) ||
                                  !IsApproximatelyEqual(previous.Y, y, positionEpsilon) ||
                                  previous.Dir != dir;

            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged && !animChanged && !positionChanged)
            {
                return false;
            }

            // Ordinary movement can use the droppable MOBMOVE stream. Teleports/warps must use a
            // reliable MOBSTATE keyframe so one lost realtime packet cannot leave the peer at the
            // pre-teleport position for the rest of the fight.
            bool moveOnly = !forceFullState && hadPrevious && !lifeChanged && !payloadChanged &&
                            !teleportDiscontinuity && (positionChanged || animChanged);
            sendStateSnapshot = !moveOnly;
            // Return a deferred MOVE before advancing the baseline. Its caller requeues the original flags.
            if (moveOnly && (!animChanged || string.IsNullOrEmpty(animPayload)) && !IsHostMobMoveDue(mob, mobSyncId))
                return false;

            // Spend repeats only on ordinary due moves. If a reliable state intervenes,
            // include the outstanding animation even on an HP-only delta and stop repeating.
            var sendAnim = animChanged;
            lock (Sync)
            {
                // A dirty delta before the next 3F sample must not undo the repair.
                // Preserve the animation key and never resurrect a purged observation.
                if (refresh && sameOwner && (observed.MobType != mobType || observed.StatePayload != statePayload) &&
                    hostObservedMobStatesBySyncId.TryGetValue(mobSyncId, out var current) &&
                    ReferenceEquals(current.MobRef, mob))
                    hostObservedMobStatesBySyncId[mobSyncId] = new HostMobObservedState(
                        current.X, current.Y, current.Dir, current.Life, current.MaxLife, current.AnimPayload,
                        current.AnimKey, mobType, statePayload, current.VisibleForSync, ft, mob);

                var baseline = new HostMobSentState(x, y, dir, life, maxLife, animPayload, mobType, statePayload);
                if (!moveOnly && StateBatchBudget.HostScope.Collecting)
                {
                    StateBatchBudget.HostScope.Pending.Enqueue(baseline);
                    sendAnim |= hostAnimRepeatsBySyncId.ContainsKey(mobSyncId);
                }
                else
                {
                    hostLastSentMobStatesBySyncId[mobSyncId] = baseline;
                    if (!moveOnly || string.IsNullOrEmpty(animPayload))
                        sendAnim |= hostAnimRepeatsBySyncId.Remove(mobSyncId);
                    else if (animChanged)
                        hostAnimRepeatsBySyncId[mobSyncId] = 2;
                    else if (hostAnimRepeatsBySyncId.TryGetValue(mobSyncId, out var remaining))
                    {
                        sendAnim = true;
                        if (remaining == 1)
                            hostAnimRepeatsBySyncId.Remove(mobSyncId);
                        else
                            hostAnimRepeatsBySyncId[mobSyncId] = remaining - 1;
                    }
                }
            }

            if (moveOnly)
            {
                moveSnapshot = new NetNode.MobMoveSnapshot(
                    mobSyncId,
                    x,
                    y,
                    dir,
                    sendAnim ? animPayload : string.Empty,
                    identityToken,
                    ft,
                    dx,
                    dy);
                return true;
            }

            // A teleport keyframe includes full identity/animation/state metadata. If the client
            // lost the sync-id binding at the same moment, the reliable packet can repair it instead
            // of arriving as an untyped position that cannot be matched safely.
            // Only a steady Active repair may omit metadata. Reliable repairs always
            // carry animation. An explicit empty state still goes out as "~".
            var sendFullMetadata = teleportDiscontinuity || typeChanged ||
                (forceFullState && (!StateBatchBudget.HostScope.Compact || payloadChanged ||
                                    BossPartRoster.IsPart(mob) || mob.elite));
            var snapshotAnimPayload = forceFullState || sendFullMetadata || sendAnim ? animPayload : string.Empty;
            var snapshotMobType = sendFullMetadata ? mobType : string.Empty;
            var snapshotStatePayload = sendFullMetadata || payloadChanged
                ? EncodeStatePayloadForWire(statePayload)
                : string.Empty;

            stateSnapshot = new NetNode.MobStateSnapshot(
                mobSyncId,
                x,
                y,
                dir,
                life,
                maxLife,
                snapshotAnimPayload,
                snapshotMobType,
                snapshotStatePayload,
                identityToken,
                ft,
                dx,
                dy);
            // The dirty queue passes no priority hint. It may have been promoted to full
            // metadata by a teleport or the sleeping-motion prefix after reading its flags.
            if (!priorityHint.HasValue && sendFullMetadata)
                s_hostFullStateIds.Add(mobSyncId);
            return true;
        }

        private static bool TryGetMobVisibilityState(Mob mob, out bool isOnScreen, out bool isOutOfGame, out double onScreenRecent)
        {
            isOnScreen = false;
            isOutOfGame = true;
            onScreenRecent = 0.0;
            if (mob == null)
                return false;

            try
            {
                isOnScreen = mob.isOnScreen;
                isOutOfGame = mob.isOutOfGame;
                onScreenRecent = mob.onScreenRecent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static HostMobSyncPriority GetHostMobSyncPriority(Mob? mob)
        {
            if (mob == null)
                return HostMobSyncPriority.Dormant;
            if (BossSyncHelpers.IsBossMob(mob) || HasValidLivingPlayerCombatTarget(mob))
                return HostMobSyncPriority.Active;

            if (TryGetMobSyncId(mob, out var syncId) && syncId >= 0 && IsMobClientVisibleForSync(syncId))
                return HostMobSyncPriority.Active;

            TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent);

            if (isOnScreen)
                return HostMobSyncPriority.Active;
            if (onScreenRecent > 0.0 || !isOutOfGame)
                return HostMobSyncPriority.MidRange;

            return HostMobSyncPriority.Dormant;
        }

        private static double GetHostStatePositionEpsilon(HostMobSyncPriority priority) =>
            priority switch
            {
                HostMobSyncPriority.Active => MobStatePositionEpsilon,
                HostMobSyncPriority.MidRange => HostMobStateMidPositionEpsilon,
                _ => HostMobStateDormantPositionEpsilon
            };

        private static string BuildHostMobStatePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            var presencePayload = BuildMobAffectPresencePayload(mob);
            // Phase 2: stamp the stable boss identity (host-only; 0 for non-bosses) so the client can
            // rebind this boss across native phase/proxy rebuilds by identity instead of proximity.
            var bossEntityId = GetOrAssignHostBossEntityId(mob);
            return BossStateSync.AppendBossState(presencePayload, mob, bossEntityId);
        }

        private static bool IsApproximatelyEqual(double a, double b, double epsilon)
        {
            return System.Math.Abs(a - b) <= epsilon;
        }

        internal static string BuildMobAffectPresencePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return string.Empty;

                StringBuilder? builder = null;
                for (int i = 0; i < affects.length; i++)
                {
                    if (TryGetDynLength(affects.getDyn(i)) <= 0)
                        continue;

                    builder ??= new StringBuilder(affects.length * 3);
                    if (builder.Length > 0)
                        builder.Append('.');

                    builder.Append(i.ToString(CultureInfo.InvariantCulture));
                }

                return builder?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string EncodeStatePayloadForWire(string? payload)
        {
            var safePayload = payload ?? string.Empty;
            return safePayload.Length == 0 ? ExplicitEmptyStatePayloadMarker : safePayload;
        }

        private static bool TryDecodeStatePayloadFromWire(string? wirePayload, out string payload)
        {
            var safePayload = wirePayload ?? string.Empty;
            if (safePayload.Length == 0)
            {
                payload = string.Empty;
                return false;
            }

            if (string.Equals(safePayload, ExplicitEmptyStatePayloadMarker, StringComparison.Ordinal))
            {
                payload = string.Empty;
                return true;
            }

            payload = safePayload;
            return true;
        }

        private static string ExtractAffectPresenceSignature(string? payload)
        {
            var parsed = ParseAffectStatePayload(payload);
            if (parsed.Count == 0)
                return string.Empty;

            var ids = new List<int>(parsed.Count);
            foreach (var affectId in parsed)
                ids.Add(affectId);
            ids.Sort();
            return string.Join(".", ids);
        }

        private void Hook_Mob_contactAttack(Hook_Mob.orig_contactAttack orig, Mob self, Entity pow)
        {
            var net = LobbySession.NetRef;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(pow))
                return;

            if (IsClient(net))
                ClearDrawOffset(self, DrawClearReason.Contact);
            orig(self, pow);

            if (!IsHost(net) || !IsPreservablePlayerCombatTargetForMob(self, pow))
                return;

            if (ShouldSendHostContactPacket(self, pow))
                TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, pow);
        }

        private void Hook_Mob_onTouch(Hook_Mob.orig_onTouch orig, Mob self, Entity atk)
        {
            var net = LobbySession.NetRef;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(atk))
                return;

            if (IsClient(net))
                ClearDrawOffset(self, DrawClearReason.Contact);
            orig(self, atk);

            if (!IsHost(net) || !IsSyncMob(self) || !IsPreservablePlayerCombatTargetForMob(self, atk))
                return;

            EnsureMobTracked(self);
            if (ShouldSendHostContactPacket(self, atk))
                TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, atk);
        }

        private void Hook_OldMobSkill_execute(Hook_OldMobSkill.orig_execute orig, OldMobSkill self, double? a)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            if (ownerMob != null && IsClient(net))
                ClearDrawOffset(ownerMob, DrawClearReason.Skill);
            int first = MobSyncTrace.BeforeExecute(ownerMob);
            using (new MobCode(ownerMob))
            using (AttackPresentation.Begin(ownerMob, self, net, s_levelIdentityToken))
                orig(self, a);

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (first >= 0)
                MobSyncTrace.AfterExecute(ownerMob!, skillId, first, s_levelIdentityToken, MobSyncNetRoleForTrace(net), Sync, MobToId);

            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            if (IsClient(net))
            {
                TrackClientOldSkill(ownerMob, skillId, OldSkillRun.Step.Execute);
                return;
            }

            if (!IsHost(net))
                return;

            // Without a charge the skill runs inside prepareOnOwnerTarget. The @oldprep that follows replays the
            // whole attack, with its data and target.
            if (AttackPresentation.IsPreparing(self))
                return;

            TrySendHostMobAttack(ownerMob, OldSkillChargeCompletePacketPrefix + skillId, false, null);
        }

        private bool Hook_OldSkill_prepare(Hook_OldSkill.orig_prepare orig, OldSkill self, int? data)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockClientPreparation(net, ownerMob, self))
                return false;

            // The lease for a different skill must not start a second room change here.
            if (ownerMob is dc.en.mob.boss.Collector collector && IsClient(net) && self!.id?.ToString() == "switchRoom")
            {
                if (!IsClientNetworkAttackReplayAllowed(ownerMob)) return false;
                // Before bid is learned, the sequence check is inactive. #1505 leaves data
                // intact. A repeat of the same visit at its destination must not move us again.
                if (data is > 0 && self.data == data && collector.phase == data % 10) return false;
            }

            var prepared = false;
            try
            {
                if (ownerMob is dc.en.mob.AmazonBase sister &&
                    !BossPartRoster.ReadyForSecondFight(sister, self.id?.ToString())) return false;
                prepared = orig(self, data);
            }
            catch (Exception error)
            {
                ReportPrepareFailure(self, ownerMob, error);
                return false;
            }

            if (!prepared || self is OldMobSkill)
                return prepared;

            if (!IsHost(net))
                return true;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return true;

            Entity? explicitTarget = null;
            try { explicitTarget = ownerMob.aTarget; } catch { }
            TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, data, explicitTarget);
            return true;
        }

        private void Hook_OldSkill_execute(Hook_OldSkill.orig_execute orig, OldSkill self, double? ratio)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            if (ownerMob != null && IsClient(net))
                ClearDrawOffset(ownerMob, DrawClearReason.Skill);
            if (self is OldMobSkill)
            {
                if (ownerMob is dc.en.mob.FlyZombie && IsClient(net) && MobSyncActive && !GuestOwns(ownerMob) &&
                    self.id?.ToString() == "birdCage")
                    NativeChildren.Execute(orig, self, ratio);
                else orig(self, ratio);
                return;
            }

            var switching = ownerMob is dc.en.mob.boss.Collector collector && IsClient(net) &&
                self!.id?.ToString() == "switchRoom" ? collector : null;
            if (switching != null) CollectorRooms.BeforeExecute(switching, self!.data);

            int first = MobSyncTrace.BeforeExecute(ownerMob);
            using (new MobCode(ownerMob))
            using (AttackPresentation.Begin(ownerMob, self, net, s_levelIdentityToken))
                orig(self, ratio);

            if (switching != null) CollectorRooms.Reconcile(switching);
            var skillId = self?.id?.ToString() ?? string.Empty;
            if (first >= 0)
                MobSyncTrace.AfterExecute(ownerMob!, skillId, first, s_levelIdentityToken, MobSyncNetRoleForTrace(net), Sync, MobToId);

            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return;

            if (!IsHost(net))
                return;

            TrySendHostMobAttack(ownerMob, OldSkillExecutePacketPrefix + skillId, false, null);
        }

        private bool Hook_OldMobSkill_prepareOnOwnerTarget(Hook_OldMobSkill.orig_prepareOnOwnerTarget orig, OldMobSkill self, bool? data, int? e)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockClientPreparation(net, ownerMob, self))
                return false;

            // Mob.fixedUpdate passes true when it takes the queued attack. @oldprep may have played that one already.
            if (data == true && clientNetworkAttackReplayDepth == 0 && IsClient(net) && ownerMob != null &&
                TrackClientOldSkill(ownerMob, self?.id?.ToString() ?? string.Empty, OldSkillRun.Step.Dequeue))
                return false;

            var prepared = false;
            var outer = AttackPresentation.Preparing;
            AttackPresentation.Preparing = self;
            try
            {
                if (ownerMob is dc.en.mob.AmazonBase sister &&
                    !BossPartRoster.ReadyForSecondFight(sister, self.id?.ToString())) return false;
                prepared = orig(self, data, e);
            }
            catch (Exception error)
            {
                ReportPrepareFailure(self, ownerMob, error);
                return false;
            }
            finally
            {
                AttackPresentation.Preparing = outer;
            }

            if (!prepared)
                return false;

            if (!IsHost(net))
                return true;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                return true;

            Entity? explicitTarget = null;
            try { explicitTarget = ownerMob.aTarget; } catch { }
            TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, e, explicitTarget);
            return true;
        }

        private void Hook_Mob_queueAttack(Hook_Mob.orig_queueAttack orig, Mob self, OldMobSkill a, bool requiresTargetInArea, int? data)
        {
            var net = LobbySession.NetRef;
            if (IsClient(net) && IsSyncMob(self) && !IsClientNetworkQueuedAttackAllowed(self) && !GuestOwns(self))
                return;

            orig(self, a, requiresTargetInArea, data);

            if (self == null || a == null)
                return;

            if (!IsHost(net))
                return;

            var skillId = a.id?.ToString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(skillId))
                return;

            EnsureMobTracked(self);
            TrySendHostMobAttack(self, skillId, requiresTargetInArea, data);
        }

        private static bool IsClientNetworkQueuedAttackAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkQueuedAttackDepth > 0 &&
                   clientNetworkQueuedAttackMob != null &&
                   SameActor(mob, clientNetworkQueuedAttackMob);
        }

        private static void WithClientNetworkQueuedAttackContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkQueuedAttackMob;
            clientNetworkQueuedAttackMob = mob;
            clientNetworkQueuedAttackDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkQueuedAttackDepth--;
                clientNetworkQueuedAttackMob = previousMob;
            }
        }

        private static bool IsClientNetworkAttackReplayAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkAttackReplayDepth > 0 &&
                   clientNetworkAttackReplayMob != null &&
                   SameActor(mob, clientNetworkAttackReplayMob);
        }

        private static void WithClientNetworkAttackReplayContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkAttackReplayMob;
            clientNetworkAttackReplayMob = mob;
            clientNetworkAttackReplayDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkAttackReplayDepth--;
                clientNetworkAttackReplayMob = previousMob;
            }
        }

        private static bool ShouldBlockAutonomousClientBossSkill(NetNode? net, Mob? ownerMob)
        {
            if (!IsClient(net) || ownerMob == null || !IsSyncMob(ownerMob) ||
                !BossSyncHelpers.IsBossMob(ownerMob))
            {
                return false;
            }

            // Network replay opens the attack directly.  A host-cued presentation lease then lets
            // delayed vanilla callbacks, projectiles, phase scripts and landing cleanup finish on
            // the client.  Outside either context the replica stays locked and cannot choose a new
            // boss attack independently.
            return !IsClientNetworkAttackReplayAllowed(ownerMob) &&
                   !IsClientBossSkillCallbackLeaseActive(KnownReplica(ownerMob));
        }

        private void Hook_MobSkill_execute(Hook_MobSkill.orig_execute orig, MobSkill self, double? ratio)
        {
            var net = LobbySession.NetRef;
            var ownerMob = self?.owner as Mob;
            if (ShouldBlockAutonomousClientBossSkill(net, ownerMob))
                return;

            if (ownerMob != null && IsClient(net))
                ClearDrawOffset(ownerMob, DrawClearReason.Skill);
            int first = MobSyncTrace.BeforeExecute(ownerMob);
            using (new MobCode(ownerMob))
            using (AttackPresentation.Begin(ownerMob, self, net, s_levelIdentityToken))
                orig(self, ratio);

            if (first < 0 && !IsHost(net))
                return;

            var skillId = self?.id?.ToString() ?? string.Empty;
            if (first >= 0)
                MobSyncTrace.AfterExecute(ownerMob!, skillId, first, s_levelIdentityToken, MobSyncNetRoleForTrace(net), Sync, MobToId);
            if (!IsHost(net))
                return;
            
            if (ownerMob != null && !string.IsNullOrWhiteSpace(skillId))
                TrySendHostMobAttack(ownerMob, NewSkillExecutePacketPrefix + skillId, false, null);
        }

    }
}
