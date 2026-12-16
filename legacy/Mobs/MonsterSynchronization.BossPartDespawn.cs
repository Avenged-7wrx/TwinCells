using System;
using System.Collections.Generic;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // Subscribe at host NetId assignment (initial registry and runtime births). A temporary
        // unregister may reuse the same id, so confirm absence on two consecutive active ticks.
        private sealed class BossPartWatchEntry
        {
            public string Type = "";
            public double X, Y;
            public int Generation, MissingTicks;
            public bool SeenAlive;
        }

        private static readonly Dictionary<int, BossPartWatchEntry> s_hostBossPartWatch = new();
        private static volatile bool s_hasWatchedBossParts;

        private const int BossPartDespawnConfirmTicks = 2;

        internal static void ScanHostBossPartDespawns(NetNode net)
        {
            if (!s_hasWatchedBossParts || !IsHost(net) || IsSyncQuiescedForTransition() ||
                !TryGetCurrentLevelIdentityToken(out var generation))
                return;

            lock (Sync)
            {
                foreach (var (id, part) in s_hostBossPartWatch)
                {
                    if (IdToMob.TryGetValue(id, out var mob) && !mob.destroyed && mob.life > 0 &&
                        MobToId.TryGetValue(mob, out var ownerId) && ownerId == id)
                    {
                        part.X = GetWorldX(mob);
                        part.Y = GetWorldY(mob);
                        part.Generation = generation;
                        part.SeenAlive = true;
                        part.MissingTicks = 0;
                        continue;
                    }
                    if (++part.MissingTicks < BossPartDespawnConfirmTicks) continue;
                    s_bossPartDespawnScratch.Add(id);
                    if (part.SeenAlive && part.Generation == generation)
                    {
                        s_hostBossPartDespawnSendScratch.Add(part);
                        s_hostBossPartDespawnSendIdScratch.Add(id);
                    }
                }
                foreach (var id in s_bossPartDespawnScratch) s_hostBossPartWatch.Remove(id);
                s_bossPartDespawnScratch.Clear();
                s_hasWatchedBossParts = s_hostBossPartWatch.Count != 0;
            }

            // Send outside the registry lock.
            for (var i = 0; i < s_hostBossPartDespawnSendIdScratch.Count; i++)
            {
                var syncId = s_hostBossPartDespawnSendIdScratch[i];
                var entry = s_hostBossPartDespawnSendScratch[i];
                try
                {
                    net.SendMobDie(syncId, entry.X, entry.Y, entry.Generation, entry.Type);
                    if (BossSyncDiag.Enabled)
                        Log.Information(
                            "[MobSync] boss-owned part despawn -> MOBDIE syncId={SyncId} type={Type}",
                            syncId,
                            entry.Type);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MobSync] boss part despawn send failed syncId={SyncId}", syncId);
                }
            }

            s_hostBossPartDespawnSendScratch.Clear();
            s_hostBossPartDespawnSendIdScratch.Clear();
        }

        internal static bool IsBossOwnedTransientPart(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                // Never the encounter boss itself.
                if (BossSyncHelpers.IsBossEncounterCombatant(mob))
                    return false;

                var level = mob._level;
                if (level != null && ReferenceEquals(level.boss, mob))
                    return false;

                return IsBossRelatedEntity(SafePartType(mob));
            }
            catch
            {
                return false;
            }
        }

        private static string SafePartType(Mob mob)
        {
            try { return BuildMobStateTypeSignature(mob); }
            catch { return string.Empty; }
        }

        /// <summary>
        /// Clears the boss-part despawn watch. Call from the level reset path, which already holds
        /// <see cref="Sync"/>.
        /// </summary>
        private static void ResetHostBossPartWatchLocked()
        {
            s_hostBossPartWatch.Clear();
            s_hasWatchedBossParts = false;
        }

        private static readonly List<int> s_bossPartDespawnScratch = new();
        private static readonly List<BossPartWatchEntry> s_hostBossPartDespawnSendScratch = new();
        private static readonly List<int> s_hostBossPartDespawnSendIdScratch = new();
    }
}
