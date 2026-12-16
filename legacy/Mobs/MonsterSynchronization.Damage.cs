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
        private static void RunWithSuppressedMobHitSend(Action action)
        {
            if (action == null)
                return;

            suppressMobHitSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobHitSendDepth--;
            }
        }

        private void Hook_Mob_onDamage(Hook_Mob.orig_onDamage orig, Mob self, AttackData i)
        {
            // Native destroy can leave an outstanding managed callback for the retired copy.
            if (self != null && IsClient(LobbySession.NetRef) && (self.destroyed || RetiredClientTarget(self))) return;
            var preDamageLife = GetMobLifeOrFallback(self, 0);
            // Lethal damage runs onDie inside orig, which removes the mob from tracking before this hook resumes.
            // Cache ids before orig so hit|life still sends when the mob is already untracked/destroyed.
            var preSyncOk = false;
            var cachedMobSyncId = -1;
            bool wasSyncMob = self != null && i != null && LobbySession.NetRef != null && IsSyncMob(self);
            if (wasSyncMob)
            {
                preSyncOk = TryGetMobSyncId(self, out cachedMobSyncId);
            }

            // Read the attack's construction input before vanilla resolves the hit: resolution
            // rewrites the per-target damage fields, and AttackData instances are recycled.
            var attackIntentDamage = ReadAttackIntentDamage(i);

            var storySource = (self is dc.en.mob.boss.Collector or dc.en.mob.boss.KingsHand or dc.en.mob.boss.death.Death or dc.en.mob.boss.DookuBeast) && IsClient(LobbySession.NetRef)
                ? DescribeStorySource(self, i) : null;

            orig(self, i);

            try
            {
                if (self == null || i == null)
                    return;

                var net = LobbySession.NetRef;
                if (net == null)
                    return;

                if (!IsSyncMob(self) && !wasSyncMob)
                    return;

                var isClient = IsClient(net);
                var suppressedClientLethal = isClient && WasClientMobDeathSuppressed(self);
                var tookLifeDelta = self.life < preDamageLife || suppressedClientLethal;
                var becameDead = self.life <= 0 || suppressedClientLethal;
                bool shouldReport = false;
                if (IsHost(net))
                {
                    shouldReport = true;
                }
                else if (isClient)
                {
                    shouldReport = IsDamageFromLocalPlayer(i);
                    // Fallback for damage-source edge cases: never drop a lethal hit report.
                    if (!shouldReport && tookLifeDelta && becameDead)
                        shouldReport = true;
                }

                if (!shouldReport)
                    return;

                if (System.Threading.Volatile.Read(ref suppressMobHitSendDepth) > 0)
                    return;

                if (!TryGetMobSyncId(self, out var mobSyncId))
                {
                    mobSyncId = preSyncOk ? cachedMobSyncId : -1;
                }

                // NetId 0 is reserved. Never report damage against it — that is the courtyard
                // syncId=0 thrash vector once the real owner was gone.
                if (mobSyncId <= 0 && !isClient)
                    return;

                // A locally lethal client hit temporarily restores the mob so the client does not
                // run an unsanctioned death. Still report life=0 to the host; reporting the restored
                // value (usually 1) was the source of elites becoming permanently unkillable.
                var life = suppressedClientLethal ? 0 : GetMobLifeOrFallback(self, 0);
                // Native onDamage can precede onDie. The host publishes the terminal
                // result from onDie after the native drops and phase decision.
                if (life <= 0 && IsHost(net) && OwnsStoryDeath(self))
                    return;
                var damageHint = isClient && shouldReport
                    ? EstimateClientAttackDamageHint(attackIntentDamage, preDamageLife, life, suppressedClientLethal)
                    : 0.0;
                var x = GetSyncX(self);
                var y = GetSyncY(self);
                if (isClient && (mobSyncId <= 0 || !ClientHitWireReady(net) || (s_retryClientHits && s_heldClientHitCount > 0)))
                {
                    if (damageHint > 0 || tookLifeDelta)
                        HoldClientHitWithSource(net, self, mobSyncId, life, damageHint, x, y, storySource);
                    // Pending input has no authoritative outcome on this client.
                    if (!self.destroyed && preDamageLife > 0) self.life = preDamageLife;
                    return;
                }
                if (isClient && BirthIsDead(mobSyncId)) return;
                var mobType = isClient ? ClientHitType(self, mobSyncId) : BuildMobStateTypeSignature(self);

                if (IsHost(net))
                {
                    var hx = GetWorldX(self);
                    var hy = GetWorldY(self);
                    var hitEvent = $"hit|{life.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    if (TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var update = new NetNode.MobEventUpdate(mobSyncId, hx, hy, NormalizeDir(self.dir), SingleEvent(hitEvent), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(update));
                        net.SendMobEvents(SingleUpdate(update));
                    }
                }

                if (IsClient(net))
                {
                    lock (Sync)
                    {
                        if (!clientLastReportedMobLife.TryGetValue(self, out var lastLife))
                        {
                            // First locally-confirmed hit for this tracked mob: establish baseline and
                            // propagate immediately when damage actually reduced life.
                            clientLastReportedMobLife[self] = life;
                            var maxLife = self.maxLife;
                            if (life >= maxLife && life > 0 && damageHint <= 0.0)
                                return;
                        }
                        else
                        {
                            // Never drop a killing blow: stale lastLife or host sync can make life look non-decreasing.
                            if (life >= lastLife)
                            {
                                var lethalReport = shouldReport && life <= 0 && lastLife > 0 && preDamageLife > 0;
                                var authoritativeProbe = shouldReport && damageHint > 0.0;
                                if (!lethalReport && !authoritativeProbe)
                                    return;
                            }

                            clientLastReportedMobLife[self] = life;
                        }
                    }

                    if (TryGetCurrentLevelIdentityToken(out var identityToken))
                        SendClientHit(net, mobSyncId, life, damageHint, x, y, mobType, identityToken, storySource);
                }
            }
            finally
            {
                TryRecoverClientSyncMobLifeAfterLocalDamage(self, preDamageLife);
                TryRecoverSuppressedClientMobDie(self, preDamageLife);
                TryRecoverSuppressedClientBossDie(self, preDamageLife);
            }
        }

    }
}
