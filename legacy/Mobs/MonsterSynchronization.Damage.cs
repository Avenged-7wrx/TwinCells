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
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private void Hook_Mob_onDamage(Hook_Mob.orig_onDamage orig, Mob self, AttackData i)
        {
            // Native destroy can leave an outstanding managed callback for the retired copy.
            if (self != null && IsClient(LobbySession.NetRef) && (self.destroyed || RetiredClientTarget(self))) return;
            if (self == null || i == null)
            {
                orig(self!, i!);
                return;
            }

            var strike = GuestStrikes.Take(self, i);
            // The enemy is dead for this player. Further strikes on it still count, but the empty place shows nothing.
            bool hidden = SwitchTable.KillPending.Enabled && KillPending.Hidden(self);
            // Before the native body: effects inside it look for the strike, and nested strikes recycle AttackData.
            // Lethal damage can also run onDie inside orig, which removes the mob from tracking.
            var sent = SendStrike(self, i, strike);
            var showing = GuestStrikes.Show(sent.Number, i);
            try
            {
                if (!hidden || sent.Number == 0) orig(self, i);
            }
            finally
            {
                GuestStrikes.EndShow(showing);
                SettleClientLife(self, strike, sent);
            }
        }

        // What the guest did with an own strike. Number is its place in GuestStrikes, or 0.
        private readonly record struct ClientStrike(long Number, bool Held, bool Lethal);

        // Reports a strike that never reached Mob.onDamage. The hook above drops one on a retired body without a report.
        internal static void ReportStrike(Mob mob, AttackData attack, in GuestStrikes.Capture strike)
        {
            if (IsClient(LobbySession.NetRef) && (mob.destroyed || RetiredClientTarget(mob))) return;
            SettleClientLife(mob, strike, SendStrike(mob, attack, strike));
        }

        // The host answers every strike that it applies or simulates. The guest records its own.
        private static ClientStrike SendStrike(Mob mob, AttackData attack, in GuestStrikes.Capture strike)
        {
            var net = LobbySession.NetRef;
            if (strike.Avatar || net == null || !net.IsAlive) return default;
            if (net.IsHost)
            {
                HostStrikes.Answer(net, mob, attack, strike);
                return default;
            }
            if (GuestOwns(mob)) return default; // the native strike is final here
            if (suppressMobHitSendDepth > 0 || !IsSyncMob(mob) || !GuestStrikes.Owns(mob, attack)) return default;

            TryGetMobSyncId(mob, out int id);
            if (id > 0 && BirthIsDead(id)) return default;
            var terms = GuestStrikes.Terms(mob, attack, mob is dc.en.mob.boss.Collector or dc.en.mob.boss.KingsHand or
                dc.en.mob.boss.death.Death or dc.en.mob.boss.DookuBeast ? DescribeStorySource(mob, attack) : null);
            double x = GetSyncX(mob), y = GetSyncY(mob);
            if (id <= 0 || !TryGetCurrentLevelIdentityToken(out int token) || !GuestStrikes.Ready(net) ||
                s_retryClientHits && s_heldClientHitCount > 0)
            {
                HoldClientHit(net, mob, id, terms, x, y);
                GuestStrikes.DropPush(mob);
                return new(0, Held: true, Lethal: false);
            }

            bool shared = CombatRules.Shared(mob), lethal = shared && strike.After <= 0 && (mob.life <= 0 || strike.Pinned);
            // A damage callback can use a temporary wrapper for the registered actor.
            Mob owner;
            lock (Sync)
            {
                owner = IdToMob.GetValueOrDefault(id, mob);
                clientLastReportedMobLife[mob] = lethal ? 0 : System.Math.Max(0, mob.life); // parts 17 and 19 read it
            }
            int taken = System.Math.Max(0, strike.Before - strike.After);
            long number = GuestStrikes.Record(owner, id, token, x, y, ClientHitType(mob, id), terms, shared ? taken : 0, attack);
            GuestStrikes.Took(number, taken);
            GuestStrikes.Claim(number, mob, lethal);
            return new(number, Held: false, lethal);
        }

        // Native code calls onDie next if life is still at zero. Only MOBDIE may do that on the guest.
        private static void SettleClientLife(Mob mob, in GuestStrikes.Capture strike, in ClientStrike sent)
        {
            if (GuestOwns(mob)) return;
            // Pending input has no authoritative outcome on this client.
            if (sent.Held && !mob.destroyed && strike.Before > 0) mob.life = strike.Before;
            if (sent.Lethal && SwitchTable.KillPending.Enabled)
                lock (Sync) KillPending.Strike(mob, sent.Number, strike.Before);
            TryRecoverClientSyncMobLifeAfterLocalDamage(mob, strike.Before);
            TryRecoverSuppressedClientMobDie(mob, strike.Before);
            TryRecoverSuppressedClientBossDie(mob, strike.Before);
        }

    }
}
