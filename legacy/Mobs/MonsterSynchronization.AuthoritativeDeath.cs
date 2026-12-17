using System;
using System.Collections.Generic;
using dc.en;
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

                    var expired = t.Generation != identityToken ||
                                  frame - t.CreatedFrame >= HostAuthoritativeDeathTombstoneRetainFrames ||
                                  (!t.RetainUntilTtl && t.SendsRemaining <= 0);
                    if (expired)
                    {
                        s_hostDeathTombstoneRemoveScratch.Add(pair.Key);
                        continue;
                    }

                    // Preserve the early burst. With retention installed, spend the same 18
                    // attempts across the TTL (at unit steps: 0..40, 56..104, 164..584).
                    // Never replay a backlog in one frame or refill the budget on a retry.
                    var sent = HostAuthoritativeDeathTombstoneResendCount - t.SendsRemaining;
                    var interval = !t.RetainUntilTtl || sent < 6
                        ? HostAuthoritativeDeathTombstoneResendIntervalFrames
                        : sent < 10 ? 16.0 : 60.0;
                    if (t.SendsRemaining > 0 && frame - t.LastSentFrame >= interval)
                    {
                        t.LastSentFrame = frame;
                        t.SendsRemaining--;
                        s_hostDeathTombstoneScratch.Add(t);
                    }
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

            s_hostDeathTombstoneStateScratch.Clear();
            var budget = new StateBatchBudget();
            for (int i = 0; i < s_hostDeathTombstoneScratch.Count; i++)
            {
                var t = s_hostDeathTombstoneScratch[i];
                if (t == null)
                    continue;

                try
                {
                    net.SendMobDie(t.SyncId, t.X, t.Y, t.Generation, t.Type);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MobSync] host tombstone MOBDIE resend failed syncId={SyncId}", t.SyncId);
                }

                var zero = new NetNode.MobStateSnapshot(
                    t.SyncId,
                    t.X,
                    t.Y,
                    t.Dir,
                    0,
                    t.MaxLife,
                    string.Empty,
                    t.Type,
                    EncodeStatePayloadForWire(t.StatePayload),
                    t.Generation,
                    frame,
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

            try { mob.life = 0; } catch { }
            try { mob.isOnScreen = false; } catch { }
            try { mob.isOutOfGame = true; } catch { }
            try { mob.lastOutOfGame = true; } catch { }
        }
    }
}
