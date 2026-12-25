using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Host-side activation pass for enemies that are near a REMOTE player but far from the host's
    /// own hero.
    /// </summary>
    /// <remarks>
    /// Dead Cells culls entities against <c>game.hero</c>. On the host that is the host's character,
    /// so an enemy standing next to the second player - but off the host's screen - is marked
    /// <c>isOutOfGame</c> and vanilla stops driving its behaviour tree.
    ///
    /// Every host-side targeting and wake routine the mod had was invoked from
    /// <c>Hook_Mob_preUpdate</c> (<c>TryApplyHostClientVisibilityInterest</c>,
    /// <c>TryAssignHostAttackTarget</c>, <c>TryMaintainHostBossSurvivorTarget</c>), and
    /// <c>TryRepairHostMobAfterPlayerCombatStateChange</c> additionally skips any mob matching
    /// <c>isOutOfGame &amp;&amp; !isOnScreen</c>. In other words the remedy for "this mob is culled"
    /// only ran for mobs that were not culled. That is the shared root cause behind three reported
    /// symptoms at once:
    ///   - malaise/dynamic mobs that appear on the client but stand still and do nothing,
    ///   - enemies that never aggro the second player when the host is elsewhere,
    ///   - bosses that stop fighting a survivor because the host's character walked away or died.
    /// A dormant mob never acquires a target, so <c>HasValidLivingPlayerCombatTarget</c> stays false,
    /// <c>ResolveHostMobSyncPriority</c> reports Dormant, and almost no state is streamed for it.
    ///
    /// This pass gives those routines a driver that does not depend on vanilla choosing to update
    /// the mob. It only ever runs on the host, only while a living remote player exists, and only
    /// promotes mobs inside a bounded box around that player - so ordinary distance culling is left
    /// intact everywhere else. The host stays the sole authority: the mob is handed to the same
    /// shared <see cref="TryAssignHostAttackTarget"/> path used by every other enemy, with all of its
    /// guards against queued/charging skills and scripted AI locks.
    /// </remarks>
    public partial class MobsSynchronization
    {
        /// <summary>
        /// Roughly one screen around the remote player. Wide enough that a mob is simulated before
        /// the second player is in weapon range, narrow enough that the host is not forced to run
        /// the whole level.
        /// </summary>
        private const double HostRemoteActivationRangeXPx = 24.0 * 32.0;

        private const double HostRemoteActivationRangeYPx = 24.0 * 18.0;

        /// <summary>Tracked mobs examined per frame. The cursor wraps, so every mob is revisited.</summary>
        private const int HostRemoteActivationScanBudgetPerFrame = 96;

        private const long HostRemoteActivationLogIntervalMs = 5000;

        private static int s_hostRemoteActivationCursor;
        private static long s_hostRemoteActivationLastLogMs;
        private static readonly List<Entity> s_hostRemoteActivationPlayers = new();
        private static readonly List<Mob> s_hostRemoteActivationMobs = new();

        // The registry retires CurrentWorld on reset (including same-seed rebuilds)
        // and disconnect. No retained proxy, request or score crosses that boundary.
        private sealed partial class HostEngagement
        {
            // How long a promotion keeps an enemy awake, in ftime units. The next native update (Entity.updateCulling #908) looks at
            // the host's own view again, takes the length of its frame off onScreenRecent and puts the enemy to sleep at zero. Then
            // it gets none of its fixed steps. A frame is one unit long at 60 fps and up to six on a slow PC (Timer.maxDeltaTime),
            // and on a full floor the pass does not come to every enemy in every frame. The game itself waits 600 units.
            internal const double AwakeFrames = 30.0;

            private static readonly ConditionalWeakTable<TrackedMobAliasCache.World, HostEngagement> Worlds = new();
            internal static HostEngagement Current => Worlds.GetOrCreateValue(TrackedMobAliasCache.CurrentWorld);
            private readonly (int Id, bool Hit)[] priority = new (int, bool)[16];
            private int count;
            private readonly HashSet<Mob> prefix = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<int, double> followed = new();

            // The observation follows only the enemies that a guest's game shows (MOBDRAW). One that stands near him unseen gets its
            // place from here, because he must find it there when it comes on his screen. A pose at the rate of the keyframes will do,
            // and nothing goes out for one that has not moved.
            internal void FollowUnseen(Mob mob)
            {
                if (!TryGetMobSyncId(mob, out int id) || id <= 0) return;
                double frame = GetCurrentFrame(mob);
                lock (Sync)
                {
                    if (hostClientInterestUsersBySyncId.ContainsKey(id) || followed.TryGetValue(id, out double last) &&
                        frame >= last && frame - last < HostActiveReliableKeyframeIntervalFrames) return;
                    followed[id] = frame;
                    EnqueueHostMobDirtyLocked(id, HostMobDirtyFlags.Move);
                }
            }

            // Draws arrive before hits in the same drain. Do not let a screenful of
            // newly visible mobs crowd out a confirmed hit. Overflow still rotates.
            internal void PrioritizeLocked(int id, bool hit)
            {
                int replace = -1;
                for (int i = 0; i < count; i++)
                {
                    if (priority[i].Id == id)
                    {
                        priority[i].Hit |= hit;
                        return;
                    }
                    if (!priority[i].Hit) replace = i;
                }
                if (count < priority.Length) priority[count++] = (id, hit);
                else if (hit && replace >= 0) priority[replace] = (id, true);
            }

            internal void CollectLocked(List<Mob> output, int total)
            {
                for (int i = 0; i < count; i++)
                {
                    var (id, hit) = priority[i];
                    if ((!hit && !hostClientInterestUsersBySyncId.ContainsKey(id)) ||
                        !TrackedMobAliasCache.MapKeys.Read(IdToMob, id, out var mob) || mob == null ||
                        !TrackedMobAliasCache.MapKeys.Read(trackedMobIndices, mob, out var index) ||
                        (uint)index >= (uint)total || !ReferenceEquals(trackedMobs[index], mob))
                        continue;
                    if (prefix.Add(mob)) output.Add(mob);
                }
                count = 0;
                int budget = System.Math.Min(HostRemoteActivationScanBudgetPerFrame, total);
                for (int scanned = 0; scanned < budget; scanned++)
                {
                    var mob = trackedMobs[s_hostRemoteActivationCursor++];
                    if (s_hostRemoteActivationCursor >= total) s_hostRemoteActivationCursor = 0;
                    if (mob != null && (prefix.Count == 0 || !prefix.Contains(mob))) output.Add(mob);
                }
                prefix.Clear();
            }
        }

        /// <summary>
        /// Collects remote players that are alive, not downed and on this host's current level.
        /// Returns false when there is nobody to activate for, which is the common single-player and
        /// "client is on another floor" case and costs nothing.
        /// </summary>
        private static bool TryCollectLivingRemotePlayers(List<Entity> destination)
        {
            destination.Clear();

            var clients = ModEntry.clients;
            var clientIds = ModEntry.clientIds;
            if (clients == null || clientIds == null)
                return false;

            var count = System.Math.Min(clients.Length, clientIds.Length);
            for (var i = 0; i < count; i++)
            {
                if (clientIds[i] <= 0)
                    continue;

                var client = clients[i];
                if (client == null)
                    continue;

                // IsHardInvalidPlayerTargetEntity already folds together destroyed/dead/untargetable,
                // the downed state and the "is this entity even on our level" identity check.
                try
                {
                    if (IsHardInvalidPlayerTargetEntity(client))
                        continue;
                }
                catch
                {
                    continue;
                }

                destination.Add(client);
            }

            return destination.Count > 0;
        }

        internal static bool IsMobNearAnyRemotePlayer(Mob mob, List<Entity> remotePlayers)
        {
            for (var i = 0; i < remotePlayers.Count; i++)
            {
                if (IsWithinRangeBox(mob, remotePlayers[i], HostRemoteActivationRangeXPx, HostRemoteActivationRangeYPx))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Runs once per host frame from the mob-sync frame loop, before the dirty queue is flushed
        /// so anything activated here streams out on the same frame.
        /// </summary>
        internal static void RunHostRemotePlayerActivationPass(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!IsIncomingMobIdentityReady())
                return;
            bool remote = TryCollectLivingRemotePlayers(s_hostRemoteActivationPlayers);
            var engagement = HostEngagement.Current;
            double frame = GetCurrentFrame(null);

            lock (Sync)
            {
                var total = trackedMobs.Count;
                engagement.PruneLocked(frame, remote);
                if (!remote) return;
                if (total <= 0)
                {
                    s_hostRemoteActivationCursor = 0;
                    s_hostRemoteActivationMobs.Clear();
                    return;
                }

                if (s_hostRemoteActivationCursor >= total)
                    s_hostRemoteActivationCursor = 0;

                s_hostRemoteActivationMobs.Clear();
                engagement.CollectLocked(s_hostRemoteActivationMobs, total);
            }

            // Target selection reads game state and takes Sync internally; never call it under lock.
            var activated = 0;
            for (var i = 0; i < s_hostRemoteActivationMobs.Count; i++)
                activated += TryActivateHostMobForRemotePlayer(s_hostRemoteActivationMobs[i]) ? 1 : 0;

            s_hostRemoteActivationMobs.Clear();

            if (activated <= 0)
                return;

            var now = Environment.TickCount64;
            if (now - s_hostRemoteActivationLastLogMs < HostRemoteActivationLogIntervalMs)
                return;

            s_hostRemoteActivationLastLogMs = now;
            Log.Information(
                "[MobAI] host activated mobs near remote player count={Count} remotePlayers={Players}",
                activated,
                s_hostRemoteActivationPlayers.Count);
        }

        /// <summary>
        /// Un-culls a single mob that the host would otherwise not simulate and lets the shared
        /// target-selection path consider both players for it. Returns true when the mob actually
        /// was asleep, so the caller can report a meaningful rate rather than a per-frame count.
        /// </summary>
        internal static bool TryActivateHostMobForRemotePlayer(Mob mob)
        {
            if (mob == null || !IsSyncMob(mob) || !IsMobHostileToPlayers(mob))
                return false;

            bool asleep, hidden;
            try
            {
                if (mob.destroyed || mob.life <= 0)
                    return false;

                asleep = mob.isOutOfGame;
                hidden = asleep || !mob.isOnScreen;
            }
            catch
            {
                return false;
            }

            if (!IsMobNearAnyRemotePlayer(mob, s_hostRemoteActivationPlayers))
                return false;

            if (hidden)
            {
                // Bring the mob back into vanilla simulation so its own behaviour tree runs. The
                // host owns AI either way - this only restores the simulation that proximity culling
                // took away because the measurement was made against the host's character.
                PromoteMobToSyncVisibleState(mob);

                // A mob that was asleep has streamed nothing for a while; make sure the replica
                // receives a full authoritative state rather than waiting for the next keyframe.
                // Every native update clears isOnScreen again outside the host's view, so that alone is
                // no wake-up: an enemy that is awake already goes the ordinary way of poses and keyframes.
                if (asleep)
                    QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState | HostMobDirtyFlags.Activation);
                else
                    HostEngagement.Current.FollowUnseen(mob);
            }

            // Shared path, same guards as every other enemy: it no-ops when the mob already holds a
            // relevant target, has a queued/charging skill, or has its AI locked by a script.
            TryAssignHostAttackTarget(mob);

            return asleep;
        }
    }
}
