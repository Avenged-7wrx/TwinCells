using System;
using System.Runtime.InteropServices;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // Where the feet of a replica go. This folder sorts behind RegistryCore, so the closure that OptClient binds keeps its name.
    public partial class MobsSynchronization
    {
        // A standing enemy has the lower edge of its cell as its place (Entity.updatePositionXY #949, op 2810). Entity.setPosPixel (#860)
        // reads the same pixel as the upper edge of the next cell. That one is the floor, and the enemy falls through it. Just above
        // the edge it stands, and the game itself puts it on the ground (ops 1781 to 1929).
        internal static double FootY(double y)
        {
            double edge = Math.Round(y / PixelsPerCase) * PixelsPerCase;
            return Math.Abs(y - edge) < .5 ? edge - .01 : y;
        }

        // A pair of Fugitives hangs under the ceiling without gravity until a hero stands below it or a blow finds it (#20201, #20203). When it drops on
        // the host's PC, neither happens to the guest's copy. It would go along into the cell of the floor and be drawn 60 px too low (#20197). Both PCs
        // choose the same place for the pair (#20191 has its own dice, thrown by the cell), and one that hangs there never changes its height.
        internal static void DropAmbush(Mob mob, double y)
        {
            if (mob is dc.en.mob.Fugitive { hasGravity: false } ambush && Math.Abs(GetWorldY(ambush) - y) >= 1) ambush.dropDown();
        }

        // The prediction of a leap can go past the floor on which the host's enemy lands. HostY is a place that this one really had.
        private static double StopAtFloor(Mob mob, double x, double y, double hostY)
        {
            int row = (int)Math.Floor(FootY(hostY) / PixelsPerCase), last = (int)Math.Floor(FootY(y) / PixelsPerCase);
            if (last <= row) return y;
            try
            {
                if (mob._level?.map is not { collisions: { } cells } map || cells.bytes is var flags && flags == IntPtr.Zero) return y;
                int width = map.wid, column = (int)Math.Floor(x / PixelsPerCase);
                last = Math.Min(last, map.hei - 1);
                if ((uint)column >= (uint)width || row < 0 || (long)last * width + column >= cells.length) return y;
                while (++row <= last)
                    // Solid ground or a platform that lets nobody through from above.
                    if ((Marshal.ReadInt32(flags, (row * width + column) * 4) & 513) != 0) return row * PixelsPerCase;
            }
            catch (Exception) { return y; } // a level that is going away
            return y;
        }

        private static bool HasGravity(Mob mob)
        {
            try { return mob.hasGravity; }
            catch (Exception) { return false; } // a released proxy
        }

        // The game moves an enemy to another floor within one step, and neither a clip nor a velocity tells it: the Runner behind its prey
        // (#28536), an elite (#1117), on a high difficulty every enemy that walks (#1115). All of them charge a skill for it, so the host's
        // enemy stands in both poses and there is no leap, no fall and no slope that the replica could follow. An up or down of less than
        // this is a step.
        private const double WarpHeightPx = 1.5 * PixelsPerCase;

        private static bool HostWarped(Mob mob, in ClientMobState last, double time, double x, double y, double dx, double dy)
        {
            const double Still = .01;
            if (!(Math.Abs(dy) < Still)) return false;
            // The last warp still waits for the next fixed step.
            bool waits = last.ForcePositionSnap && last.ForceVerticalPositionSnap;
            if (!waits && (!(Math.Abs(dx) < Still && Math.Abs(last.Dx) < Still && Math.Abs(last.Dy) < Still && Math.Abs(y - last.Y) >= WarpHeightPx) || FallsTo(mob, x, y))) return false;
            return HasGravity(mob) && Math.Abs(GetWorldY(mob) - OwnPushLead(mob, time).Y - y) >= ClientGroundedBelowHostRecoveryDistancePx;
        }

        // The host's enemy has fallen, and the poses of its fall are lost. The replica is on its way down to the same ground already: the first floor below it is
        // the one on which the host's enemy stands. The correction of a boss jumps from 72 px on, in the air as well, so it has to be nearer.
        private static bool FallsTo(Mob mob, double x, double y)
        {
            try
            {
                double here = GetWorldX(mob), height = GetWorldY(mob);
                return mob.hasGravity && mob.dy + mob.bdy > .01 && y > height &&
                    Math.Abs(x - here) < (BossSyncHelpers.IsBossMob(mob) ? ClientBossHardSnapDistancePx : ClientGroundedBelowHostRecoveryMaxHorizontalDriftPx) &&
                    Math.Abs(StopAtFloor(mob, here, y + PixelsPerCase, height) - y) < .5;
            }
            catch (Exception) { return false; } // a released proxy
        }

        // A BatDasher and a Harpy find the angle of a dash late in their wind-up (#19622, #20267), and in every step of it they take their velocity from there
        // (#19629, #20281). A replica that has not seen that part of the wind-up dashes along its last angle, at first to the right, while the correction
        // pulls it back to the host's enemy, which has gone the other way. The pose tells the angle.
        private const double DashSpeed = .3;

        private static void AimDash(Mob mob, double dx, double dy)
        {
            if (!(dx * dx + dy * dy >= DashSpeed * DashSpeed)) return;
            try
            {
                if (mob is dc.en.mob.BatDasher { charging: true } bat) bat.chargeAng = Math.Atan2(dy, dx);
                else if (mob is dc.en.mob.Harpy { charging: true } harpy) harpy.chargeAng = Math.Atan2(dy, dx);
            }
            catch (Exception) { /* a proxy that is going away */ }
        }

        private sealed partial class ClientMobDraw
        {
            // The host's enemy stands on a lower floor and the replica on an upper one: a ledge has held the replica back, or it has been
            // bound there. The correction pushes nothing down, and across floors it does not work sideways either. A replica that falls by
            // itself is off the ledge before this many steps are over.
            // Or the host's enemy stands on an upper floor, too far beside the replica for the recovery from below: it has warped there, and a newer pose
            // has overtaken the one that shows the warp.
            private const int ApartSteps = 8;
            private int apart;
            private double apartAt = double.NaN;

            internal bool LeftOnAnotherFloor(bool free, double fall, double hostSpeed, double y)
            {
                bool stands = Math.Abs(y - apartAt) < Still;
                apartAt = y;
                if (!free || !stands || !(Math.Abs(hostSpeed) < Still) || !(Math.Abs(fall) >= ClientGroundedBelowHostRecoveryDistancePx) || fall < 0 && Hops) apart = 0;
                else if (++apart == ApartSteps)
                {
                    apart = 0;
                    (fall < 0 ? SnapCounters.Floor : SnapCounters.Down).Add();
                    return true;
                }
                return false;
            }

            // The recovery from below the floor asks whether the host's enemy stands. At the top of a hop it has hardly any speed either, and when a
            // strike stops it in its fall. The replica can be on the ground by then: the partner has thrown only the host's enemy, or a second strike
            // has found it in the air. So every speed counts as a hop, and so does the first pose without one. The enemy stands if its feet are on the
            // edge of a cell, or on a slope if the next pose a fixed step later is at rest too. Gravity lets nobody hang for that long.
            private double restsSince = double.NaN;
            internal bool Hops { get; private set; }

            private void ObserveHeight(double time, double y, double dy)
            {
                // The wire rounds a place to 1/16 px.
                bool rests = Math.Abs(dy) < Still, edge = Math.Abs(y - Math.Round(y / PixelsPerCase) * PixelsPerCase) < .07;
                if (!rests || edge) restsSince = double.NaN;
                else if (double.IsNaN(restsSince)) restsSince = time;
                Hops = !(rests && (edge || time - restsSince >= MobConvergence.FtimePerFixedStep));
            }

            internal static void CountRewrapped() => SnapCounters.Rewrapped.Add();
        }
    }
}