using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Tools;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        internal static void Hook_Mob_onDie(Hook_Mob.orig_onDie orig, Mob self)
        {
            var lifecycleGeneration = 0;
            var lifecycleNetId = -1;
            var authoritativeClientDeath = false;
            if (self != null && IsClient(LobbySession.NetRef) &&
                ClientDeathAuthorized(self) &&
                TryGetMobSyncId(self, out lifecycleNetId) &&
                TryGetCurrentLevelIdentityToken(out lifecycleGeneration))
            {
                lock (Sync)
                {
                    if (WaitForPlannedNativeDeathLocked(lifecycleNetId))
                    {
                        AcceptClientDeathLocked(lifecycleNetId);
                        return;
                    }
                    if (s_clientMobLifecycle.IsDead(lifecycleGeneration, lifecycleNetId))
                        return;
                }

                authoritativeClientDeath = true;
            }

            if (ShouldSuppressClientBossDie(self))
            {
                MarkSuppressedClientBossDie(self);
                MarkSuppressedClientMobDie(self);
                return;
            }

            var shouldSendDie = false;
            var deathGeneration = 0;
            var dieSyncId = -1;
            var dieX = 0.0;
            var dieY = 0.0;
            var dieType = string.Empty;
            NetNode? dieNet = null;
            var isClient = false;
            var isBossDeathCandidate = false;
            if (self != null)
            {
                dieNet = LobbySession.NetRef;
                isClient = IsClient(dieNet);
                isBossDeathCandidate = BossSyncHelpers.IsBossMob(self);

                // A confirmed actor may enter native death and retire its own attached parts.
                if (isClient && IsSyncMob(self) &&
                    !ClientDeathAuthorized(self))
                {
                    MarkSuppressedClientMobDie(self);
                    try
                    {
                        if (self.life <= 0)
                            self.life = GetClientAuthoritativeLifeFallback(self, 1);
                    }
                    catch
                    {
                    }

                    return;
                }

                if (suppressMobDieSendDepth <= 0 && dieNet != null &&
                    dieNet.IsAlive &&
                    dieNet.IsHost &&
                    TryGetMobSyncId(self, out dieSyncId) && TryGetCurrentLevelIdentityToken(out deathGeneration))
                {
                    shouldSendDie = true;
                    dieX = GetSyncX(self);
                    dieY = GetSyncY(self);
                    dieType = BuildMobStateTypeSignature(self);
                }
            }

            var runtimeBirth = authoritativeClientDeath ? RuntimeDeathOwner(self) : null;
            using (TwinCells.Modes.SharedLoot.SharedLootRun.Mob(authoritativeClientDeath ? lifecycleNetId : shouldSendDie ? dieSyncId : -1)) orig(self);

            if (self == null)
                return;

            CompleteRuntimeDeath(runtimeBirth, self);
            ClearSuppressedClientBossDie(self);

            if (authoritativeClientDeath)
            {
                var stillAlive = false;
                try { stillAlive = !self.destroyed && !self.onDieDone && self.life > 0; } catch { }
                if (!stillAlive)
                {
                    lock (Sync)
                    {
                        s_clientMobLifecycle.MarkDead(lifecycleGeneration, lifecycleNetId);
                        if (isBossDeathCandidate && ReferenceEquals(s_storyRewardSession, dieNet) &&
                            s_birthById.TryGetValue(lifecycleNetId, out var birth) && !birth.Ambiguous && birth.Spawn.Known)
                            s_completedStoryBirths.Add((lifecycleGeneration, lifecycleNetId, birth.Type, birth.Spawn));
                    }
                }
            }

            if (shouldSendDie)
            {
                if (BossPartRoster.IsPart(self)) MarkHostMobRegistryDirtyForRuntimeSpawn();
                PublishCompletedMobDeath(self, dieNet, dieSyncId, dieX, dieY, dieType, deathGeneration, isBossDeathCandidate);
                return;
            }
            lock (Sync) RemoveTrackedMobLocked(self, "on_die");
        }

        private static void RunWithSuppressedMobDieSend(Action action)
        {
            if (action == null)
                return;

            suppressMobDieSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobDieSendDepth--;
            }
        }

    }
}
