using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // Per-binding state is protected by Sync.
        // The HP that the guest's own unanswered strikes took from an ordinary mob or an elite. GuestStrikes has the
        // strikes. Every write of the replica's life reads this sum.
        private static readonly Dictionary<Mob, (long Sum, int Count)> clientOpenDamage =
            new(ReferenceEqualityComparer.Instance);
        // The numbers and flashes that this screen still takes for hits that the host reports. The game itself shows every one, so
        // the budget is for the screen and not for one enemy: two quick strikes on the same one are two numbers. It covers a swing
        // into a crowd and a fast weapon for as long as one likes. A tick of fire or poison leaves room for the next strike.
        private const double FeedbackBurst = 30, FeedbackPerMs = .06, FeedbackForStrikes = 15;
        private static double s_feedbackLeft = FeedbackBurst;
        private static long s_feedbackAt;
        private static readonly HashSet<Mob> clientStateThisPass =
            new(ReferenceEqualityComparer.Instance);

        [ThreadStatic] private static bool consumingLiveClientStates;

        internal static Func<NetNode, ulong>? ClientWireIndex;

        // The ticket that numbers the guest's strikes, or 0 while the wire is closed. A replay without an epoch gate
        // has one endless ticket.
        internal static ulong StrikeTicket(NetNode net) =>
            ClientWireIndex != null ? ClientWireIndex(net) : ClientHitWireReady(net) ? 1UL : 0;

        internal static void AddOpenDamage(Mob owner, int removed)
        {
            lock (Sync)
            {
                ref var open = ref CollectionsMarshal.GetValueRefOrAddDefault(clientOpenDamage, owner, out _);
                open = (open.Sum + removed, open.Count + 1);
            }
        }

        internal static void ReleaseOpenDamage(Mob owner, int removed)
        {
            lock (Sync)
            {
                if (!clientOpenDamage.TryGetValue(owner, out var open)) return;
                if (open.Count > 1) clientOpenDamage[owner] = (open.Sum - removed, open.Count - 1);
                else clientOpenDamage.Remove(owner);
            }
        }

        internal static void CutOpenDamage()
        {
            lock (Sync)
            {
                clientOpenDamage.Clear();
                KillPending.ForgetAll();
            }
        }

        // One strike has its answer, or will never get one. Legacy stands for none.
        internal static void CloseStrike(Mob owner, int id, long number, int removed, HitOutcome outcome, int life)
        {
            lock (Sync)
            {
                if (removed > 0) ReleaseOpenDamage(owner, removed);
                if (SwitchTable.KillPending.Enabled) KillPending.Settle(owner, id, number, outcome, life);
                AnswerWaitingCues(owner, outcome == HitOutcome.None);
            }
        }

        // The host snapshot stays intact. With an answer per strike the subtraction is exact, also when both players hit
        // the same enemy. The game sees at least one HP, because only MOBDIE may end it.
        private static int ClientLifeForWrite(Mob mob, int hostLife)
        {
            lock (Sync)
            {
                if (SwitchTable.KillPending.Enabled && KillPending.Blocks(mob)) return 1;
                return clientOpenDamage.TryGetValue(mob, out var open) && CombatRules.Shared(mob)
                    ? (int)Math.Max(1, hostLife - open.Sum) : hostLife;
            }
        }

        // What the bar shows after a local hit that the game takes for a kill.
        private static int DisplayedClientLife(Mob mob, int fallbackLife) => Math.Clamp(
            ClientLifeForWrite(mob, GetClientAuthoritativeLifeFallback(mob, fallbackLife)), 1, Math.Max(1, mob.maxLife));

        // A native callback can bring a temporary wrapper of a registered replica.
        internal static Mob RegisteredReplica(Mob mob)
        {
            lock (Sync) return TryClientPointerOwner(mob, out int id) ? IdToMob.GetValueOrDefault(id, mob) : mob;
        }

        // The same for the calls that come in every frame. After a collection of the game's memory an enemy can come under a second wrapper for
        // good, most of all behind a Continue, where a new enemy lies at the address of an old one. Its pose, its attacks and the lock of its
        // brain are kept under the first one. Without this no pose moved the replica any more, and it walked and fought by its own mind.
        private static Mob KnownReplica(Mob mob)
        {
            lock (Sync)
            {
                if (clientMobTargets.ContainsKey(mob) || !TryClientPointerOwner(mob, out int id) || !IdToMob.TryGetValue(id, out var known) ||
                    ReferenceEquals(known, mob)) return mob;
                ClientMobDraw.CountRewrapped();
                return known;
            }
        }

        private static void ForgetClientHitStateLocked(Mob mob)
        {
            if (clientOpenDamage.Remove(mob) || GuestStrikes.AnyHold) GuestStrikes.Forget(mob);
            clientStateThisPass.Remove(mob);
            KillPending.Forget(mob);
        }

        private static void ResetClientHitStateLocked()
        {
            GuestStrikes.Cut();
            clientOpenDamage.Clear();
            clientStateThisPass.Clear();
            KillPending.ForgetAll();
        }

        // Game thread only.
        private static bool ReserveClientHitFeedback(bool tick, long now)
        {
            s_feedbackLeft = Math.Min(FeedbackBurst, s_feedbackLeft + Math.Max(0, now - s_feedbackAt) * FeedbackPerMs);
            s_feedbackAt = now;
            if (s_feedbackLeft < (tick ? FeedbackForStrikes + 1 : 1))
            {
                CombatCounters.PartnerSkipped.Add();
                return false;
            }
            s_feedbackLeft--;
            CombatCounters.PartnerShown.Add();
            return true;
        }

        // A hit of another player, or of anything that the host simulates. It runs before the deaths of this frame, so a
        // killing blow shows its number too.
        internal static void ShowPartnerHit(in NetNode.MobHit row)
        {
            if (row.Outcome != HitOutcome.Hit || row.Terms.Dmg <= 0 || IsSyncQuiescedForTransition()) return;
            Mob? mob;
            lock (Sync)
                if (row.Generation != s_levelIdentityToken || BirthIsDead(row.MobIndex) ||
                    !IdToMob.TryGetValue(row.MobIndex, out mob)) return;
            TryShowPartnerHit(mob, row.Terms.Dmg, row.UserId, row.Terms.Kind);
        }

        private static void TryShowPartnerHit(Mob mob, int damage, int actor, int kind)
        {
            try
            {
                if (NativeDeathCompleted(mob) || mob._level == null || IsMobCulledLocally(mob) ||
                    !mob.isOnScreen || !mob.visible || mob.spr == null ||
                    !ReserveClientHitFeedback(kind != 0, Environment.TickCount64)) return;

                int palette = FrameFixRules.PaletteId(actor, PlayerTint.TwoPlayerProfile);
                FrameFixRules.TintMultipliers(palette, out var r, out var g, out var b);
                int rgb = ((int)Math.Round(255 * r) << 16) | ((int)Math.Round(255 * g) << 8) | (int)Math.Round(255 * b);
                PartnerHitEffects.Show(mob, damage, rgb);
                if (kind != 0) return;
                // His mirrored swing no longer reaches Mob.onDamage, which has played these. A burn tick is silent and still.
                PartnerHitEffects.Flinch(mob, actor);
                PartnerHitEffects.Impact(mob, damage, actor);
            }
            catch (Exception)
            {
                // A missing visual binding or a retired sprite must never interrupt combat delivery.
                return;
            }
        }

        // Optional proxy calls, resolved once on first use. Entity.popDamage requires AttackData
        // and changes damage counters. popText uses the same native text renderer with its own index.
        private static class PartnerHitEffects
        {
            private static readonly Action<dc.Entity, int, double?, double?>? Blink = typeof(dc.Entity)
                .GetMethod("colorBlink", new[] { typeof(int), typeof(double?), typeof(double?) })
                ?.CreateDelegate<Action<dc.Entity, int, double?, double?>>();
            private static readonly Func<dc.Entity, dc.String, int, object>? PopText = typeof(dc.Entity)
                .GetMethod("popText", new[] { typeof(dc.String), typeof(int) })
                ?.CreateDelegate<Func<dc.Entity, dc.String, int, object>>();
            private static readonly Action<Mob, dc.tool.atk.AttackData>? Sound = typeof(Mob)
                .GetMethod("playDamageSounds", new[] { typeof(dc.tool.atk.AttackData) })
                ?.CreateDelegate<Action<Mob, dc.tool.atk.AttackData>>();
            private static readonly Action<dc.Fx, dc.tool.atk.AttackData, dc.Entity>? Blood = typeof(dc.Fx)
                .GetMethod("bloodHit", new[] { typeof(dc.tool.atk.AttackData), typeof(dc.Entity) })
                ?.CreateDelegate<Action<dc.Fx, dc.tool.atk.AttackData, dc.Entity>>();

            internal static void Show(Mob mob, int damage, int rgb)
            {
                if (Blink == null || PopText == null) return;
                Blink(mob, rgb, .5, .15);
                PopText(mob, damage.ToString(CultureInfo.InvariantCulture).AsHaxeString(), rgb);
            }

            private static readonly Action<dc.Entity, double>? Recoil = typeof(dc.Entity)
                .GetMethod("recoil", new[] { typeof(double) })?.CreateDelegate<Action<dc.Entity, double>>();
            private static readonly Action<dc.Entity, double>? Squash = typeof(dc.Entity)
                .GetProperty("hitDistort")?.SetMethod?.CreateDelegate<Action<dc.Entity, double>>();

            private static dc.Entity? Avatar(int actor) =>
                LobbySession.NetRef is { } net && ModEntry.TryGetClientIndex(net.id, actor, out int index) &&
                ModEntry.clients[index] is { destroyed: false } avatar ? avatar : null;

            // Entity.onDamage and Mob.onDamage do the same for an own hit. Both only change how the sprite is drawn, so they
            // write no place, no velocity and no affect.
            internal static void Flinch(Mob mob, int actor)
            {
                try
                {
                    int away = Avatar(actor) is { } from ? GetWorldX(mob) < GetWorldX(from) ? -1 : 1 : -NormalizeDir(mob.dir);
                    Recoil?.Invoke(mob, away * 7.0);
                    if (mob._infos?.props?.noHitDistort != true) Squash?.Invoke(mob, 1);
                }
                catch (Exception) { return; } // the number and the flash have shown the hit
            }

            // For presentation only. This attack never goes to hit or applyAttackResult.
            internal static void Impact(Mob mob, int damage, int actor)
            {
                if (Sound == null || Blood == null || Avatar(actor) is not { } avatar ||
                    dc.tool.atk.AttackUtils.Class?.createFromHero?.Invoke(avatar, (double)damage, 1) is not { } attack) return;
                attack.finalDmg = attack.inflictedDmg = damage;
                attack.lastHitTarget = mob; // hitInit sets it. The blood starts between the two.
                Sound(mob, attack);
                if (mob._level?.fx is { } fx) Blood(fx, attack, mob);
            }
        }
    }
}
