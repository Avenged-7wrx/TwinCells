using System;
using System.Collections.Generic;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using TwinCells.Platform;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        internal static void RememberHostDeathTombstoneLocked(Mob mob, int syncId, double x, double y, int generation)
        {
            if (mob == null || syncId < 0 || generation <= 0)
                return;

            var dir = 0;
            try { dir = NormalizeDir(mob.dir); } catch { }

            var type = string.Empty;
            try { type = BuildMobStateTypeSignature(mob); } catch { }

            var statePayload = string.Empty;
            try { statePayload = BuildHostMobStatePayload(mob); } catch { }

            var tombstone = new HostDeathTombstone
            {
                SyncId = syncId,
                Generation = generation,
                X = x,
                Y = y,
                Dir = dir,
                MaxLife = Math.Max(1, SafeMobMaxLife(mob)),
                Type = type,
                StatePayload = statePayload,
                CreatedFrame = GetCurrentFrame(mob),
                LastSentFrame = -99999.0,
                SendsRemaining = HostAuthoritativeDeathTombstoneResendCount
            };

            if (BossPartRoster.IsPart(mob)) RegistryBatch.PartChanged = true;
            if (SwitchTable.TombstoneDiet.Enabled &&
                (TombstoneSchedule.Encounter(mob) || BossSyncHelpers.IsBossMob(mob) || s_storyFinishers.ContainsKey(syncId)))
                TombstoneSchedule.Bosses.Add(tombstone, Sync);
            s_hostDeathTombstonesBySyncId[syncId] = tombstone;
        }

        private static int SafeMobMaxLife(Mob mob)
        {
            try
            {
                return mob.maxLife > 0 ? mob.maxLife : 1;
            }
            catch
            {
                return 1;
            }
        }

        internal static void FlushHostDeathTombstoneResends(NetNode net)
        {
            if (!IsHost(net))
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            s_hostDeathTombstoneScratch.Clear();
            s_hostDeathTombstoneRemoveScratch.Clear();
            var frame = GetCurrentFrame(null);
            lock (Sync)
            {
                if (s_hostDeathTombstonesBySyncId.Count == 0)
                    return;

                foreach (var pair in s_hostDeathTombstonesBySyncId)
                {
                    var t = pair.Value;
                    if (t == null)
                        continue;

                    // Part 19 can promote a record between creation and this
                    // flush. Charge only actual sends against its original budget.
                    int sent = HostAuthoritativeDeathTombstoneResendCount - t.SendsRemaining;
                    bool diet = TombstoneSchedule.Short(t);
                    double lastAge = t.LastSentFrame - t.CreatedFrame;
                    var expired = t.Generation != identityToken ||
                                  frame - t.CreatedFrame >= HostAuthoritativeDeathTombstoneRetainFrames ||
                                  (!t.RetainUntilTtl && t.SendsRemaining <= 0) ||
                                  (diet && lastAge >= MobRepair.Last);
                    if (expired)
                    {
                        MobCounters.TakeDeath(t.SyncId, t.Generation);
                        s_hostDeathTombstoneRemoveScratch.Add(pair.Key);
                        continue;
                    }

                    if (diet)
                    {
                        // Absolute deadlines. A stalled frame covers all elapsed
                        // slots with one attempt, never a backlog on subsequent frames.
                        double due = sent == 0 ? HostAuthoritativeDeathTombstoneResendIntervalFrames :
                            lastAge < MobRepair.Second ? MobRepair.Second : MobRepair.Last;
                        if (frame - t.CreatedFrame < due)
                            continue;
                    }
                    else
                    {
                        // Original burst and retained TTL tail (0..40, 56..104, 164..584).
                        double interval = !t.RetainUntilTtl || sent < 6
                            ? HostAuthoritativeDeathTombstoneResendIntervalFrames
                            : sent < 10 ? 16.0 : 60.0;
                        if (t.SendsRemaining <= 0 || frame - t.LastSentFrame < interval)
                            continue;
                    }
                    t.LastSentFrame = frame;
                    t.SendsRemaining--;
                    s_hostDeathTombstoneScratch.Add(t);
                }

                if (s_hostDeathTombstoneRemoveScratch.Count > 0)
                {
                    for (int i = 0; i < s_hostDeathTombstoneRemoveScratch.Count; i++)
                        s_hostDeathTombstonesBySyncId.Remove(s_hostDeathTombstoneRemoveScratch[i]);
                    s_hostDeathTombstoneRemoveScratch.Clear();
                }
            }

            if (s_hostDeathTombstoneScratch.Count == 0)
                return;

            using var source = new MobCounters.Tag(MobCounters.Source.Tombstone);
            s_hostDeathTombstoneStateScratch.Clear();
            var budget = new StateBatchBudget();
            for (int i = 0; i < s_hostDeathTombstoneScratch.Count; i++)
            {
                var t = s_hostDeathTombstoneScratch[i];
                if (t == null)
                    continue;

                // An enemy that has left without a death (RememberDepartureLocked). MOBDIE would kill the guest's copy.
                bool departed = t.MaxLife == 0;
                if (!departed) try
                {
                    net.SendMobDie(t.SyncId, t.X, t.Y, t.Generation, t.Type);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MobSync] host tombstone MOBDIE resend failed syncId={SyncId}", t.SyncId);
                }

                if (!departed && TombstoneSchedule.Short(t) && t.SendsRemaining != HostAuthoritativeDeathTombstoneResendCount - 1)
                    continue;

                var zero = new NetNode.MobStateSnapshot(
                    t.SyncId,
                    t.X,
                    t.Y,
                    t.Dir,
                    0,
                    t.MaxLife,
                    string.Empty,
                    t.Type,
                    departed ? string.Empty : EncodeStatePayloadForWire(t.StatePayload),
                    t.Generation,
                    departed ? 0.0 : frame,
                    0.0,
                    0.0);

                if (budget.StartNextBatch(zero))
                {
                    TrySendHostStatesBatchAsync(net, s_hostDeathTombstoneStateScratch);
                    s_hostDeathTombstoneStateScratch.Clear();
                }
                s_hostDeathTombstoneStateScratch.Add(zero);
                if (s_hostDeathTombstoneStateScratch.Count >= 32)
                {
                    budget = default;
                    TrySendHostStatesBatchAsync(net, s_hostDeathTombstoneStateScratch);
                    s_hostDeathTombstoneStateScratch.Clear();
                }
            }

            if (s_hostDeathTombstoneStateScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, s_hostDeathTombstoneStateScratch);
                s_hostDeathTombstoneStateScratch.Clear();
            }

            s_hostDeathTombstoneScratch.Clear();
        }

        internal static void FlushPendingClientAuthoritativeDeaths()
        {
            if (!IsClient(LobbySession.NetRef))
                return;

            var frame = GetCurrentFrame(null);
            lock (Sync)
            {
                if (s_pendingCulledMobDeaths.Count == 0)
                    return;

                s_pendingCulledMobDeathsScratch.Clear();
                s_pendingCulledMobDeathsScratch.AddRange(s_pendingCulledMobDeaths);
            }

            for (int i = 0; i < s_pendingCulledMobDeathsScratch.Count; i++)
            {
                var mob = s_pendingCulledMobDeathsScratch[i];
                if (mob == null)
                    continue;

                try
                {
                    if (mob.destroyed)
                    {
                        ClearPendingClientAuthoritativeDeath(mob);
                        continue;
                    }
                }
                catch
                {
                    ClearPendingClientAuthoritativeDeath(mob);
                    continue;
                }

                var firstFrame = frame;
                lock (Sync)
                {
                    if (s_pendingCulledMobDeathFirstFrame.TryGetValue(mob, out var storedFrame))
                        firstFrame = storedFrame;
                }

                var age = frame - firstFrame;
                var culled = IsMobCulledLocally(mob);

                if (culled && age < ClientPendingCulledDeathHideFrames)
                    continue;

                if (culled)
                {
                    HideClientDeadGhost(mob);
                    ClearPendingClientAuthoritativeDeath(mob);
                    continue;
                }

                if (RunAuthoritativeClientDeathNow(mob))
                    ClearPendingClientAuthoritativeDeath(mob);
            }

            s_pendingCulledMobDeathsScratch.Clear();
        }

        internal static void ClearPendingClientAuthoritativeDeath(Mob mob)
        {
            lock (Sync)
            {
                s_pendingCulledMobDeaths.Remove(mob);
                s_pendingCulledMobDeathFirstFrame.Remove(mob);
            }
        }

        internal static bool RunAuthoritativeClientDeathNow(Mob mob)
        {
            if (mob == null || NativeDeathCompleted(mob))
                return true;

            try
            {
                RunWithAuthoritativeClientMobDie(mob, () =>
                {
                    RunWithSuppressedMobDieSend(() =>
                    {
                        mob.life = 0;
                        mob.onDie();
                    });
                });

                var animManager = GetMobAnimManager(mob);
                if (animManager?.stack != null)
                {
                    while (animManager.stack.length > 0)
                        animManager.stack.pop();
                }

                return true;
            }
            catch
            {
                HideClientDeadGhost(mob);
                return true;
            }
        }

        internal static void HideClientDeadGhost(Mob mob)
        {
            if (mob == null)
                return;

            NativeChildren.Leaving(mob);
            try { mob.life = 0; } catch { }
            try { mob.isOnScreen = false; } catch { }
            try { mob.isOutOfGame = true; } catch { }
            try { mob.lastOutOfGame = true; } catch { }
        }
    }
}
