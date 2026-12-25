using System;
using System.Diagnostics;
using dc;
using dc.en;
using dc.libs.heaps.slib._AnimManager;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private static void ApplyInterpolatedState(Mob self)
        {
            ClientMobState target;
            ClientMobDraw? draw;
            double attackStart;
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(self, out target))
                    return;
                draw = ClientMobDraw.Find(self);
                if (!clientNetworkAttackStartFrame.TryGetValue(self, out attackStart)) attackStart = double.NaN;
            }

            // Life/death must sync even when the mob is far/off-screen (visual interpolation stays gated below).
            ApplyAuthoritativeLifeState(self, target.Life, target.MaxLife);
            bool returned = false;
            if (SwitchTable.KillPending.Enabled)
            {
                if (KillPending.Freeze(self))
                {
                    draw?.Cut();
                    draw?.EndPushes(CombatCounters.PushCut);
                    return;
                }
                // It stood still while the host's enemy went on. Show it where that one is now.
                returned = KillPending.TakeReturned(self);
                if (returned)
                    target = target.WithSnap(System.Math.Abs(target.Y - GetWorldY(self)) > PixelsPerCase / 2);
            }

            if (!ShouldProcessClientVisualState(self))
            {
                draw?.ObserveCorrection(0);
                draw?.Cut();
                draw?.EndPushes(CombatCounters.PushCut);
                draw?.EndRest();
                return;
            }

            if (BossSyncHelpers.IsBossMob(self))
            {
                // The correction of a boss works sideways at any height, so the recovery from below reaches it everywhere.
                if (draw?.LeftOnAnotherFloor(HasGravity(self) && target.Y > GetWorldY(self), target.Y - GetWorldY(self), target.Dy, GetWorldY(self)) == true)
                    target = target.WithSnap(true);
                var start = draw?.Snapshot(GetWorldX(self), GetWorldY(self)) ?? default;
                bool positioned = ApplyAuthoritativeBossTransform(self, target, draw?.Hops == true, out bool placed, out bool safeLanding);
                if (positioned)
                    draw?.FinishStep(in start, GetWorldX(self), GetWorldY(self), placed,
                        IsClientNetworkAttackActive(self), safeLanding, boss: true);
                else
                    draw?.Cut();
                return;
            }

            var forcePositionSnap = target.ForcePositionSnap;
            var forceVerticalPositionSnap = target.ForceVerticalPositionSnap;

            bool hasGravity;
            try
            {
                DropAmbush(self, target.Y);
                hasGravity = self.hasGravity;
            }
            catch
            {
                hasGravity = true;
            }

            var networkAttackActive = IsClientNetworkAttackActive(self);
            // The boss path above also uses attack leases for non-attack presentation.
            draw?.ObserveAttack(attackStart);
            // An enemy that the guest has just thrown up during its attack is not leaping.
            bool pushed = draw?.Pushed == true;
            var jumpLikeMotion =
                hasGravity &&
                (IsJumpLikeAnimPayload(target.AnimPayload) ||
                 (networkAttackActive && !pushed &&
                  double.IsFinite(target.Dy) &&
                  System.Math.Abs(target.Dy) > ClientJumpVelocityEpsilon));
            var preserveLocalMotion = HasLocalQueuedOrChargingSkill(self) || networkAttackActive;
            // The player has frozen, stunned or rooted it, and the host's enemy walks or leaps on until it hears of that.
            bool rests = draw != null && !forcePositionSnap && !forceVerticalPositionSnap &&
                draw.Holds(GuestStrikes.Rests(self), target.Dx != 0 || target.Dy != 0);
            bool climbs = !forcePositionSnap && !forceVerticalPositionSnap &&
                draw?.Climbs(rests, hasGravity, target.Y - GetWorldY(self), target.Dy, GetWorldY(self)) == true;
            // Beside the host's enemy because the player has stopped it there. The height in the host's pose belongs to another place.
            bool aside = rests || climbs || hasGravity && !forcePositionSnap && !forceVerticalPositionSnap && draw?.StandsAside == true;
            if (aside) jumpLikeMotion = false;
            // A jump that is forced in X alone keeps the height of the replica, and nine cells below it every pose forces one again.
            if (draw?.LeftOnAnotherFloor(hasGravity && !aside && !pushed && !jumpLikeMotion && !forceVerticalPositionSnap,
                target.Y - GetWorldY(self), target.Dy, GetWorldY(self)) == true)
                forcePositionSnap = forceVerticalPositionSnap = true;

            // The host position remains authoritative even while a native attack animation/action is
            // running on the replica. Previously those attack windows skipped position convergence,
            // so charges/elite skills could run locally for seconds and permanently diverge online.
            // Keep the native action for visuals, but continuously and safely converge it to the host.
            {
                var currentX = GetWorldX(self);
                var currentY = GetWorldY(self);
                var start = draw?.Snapshot(currentX, currentY) ?? default;
                var interpolationAlpha = GetClientInterpolationAlpha();
                if (!hasGravity && networkAttackActive) AimDash(self, target.Dx, target.Dy);
                if (!hasGravity && TwinCells.Platform.SwitchTable.MobPrediction.FlyerAlpha)
                    interpolationAlpha = System.Math.Max(interpolationAlpha, MobConvergence.FlyerAlpha);

                // A short, horizontal knockback can trip the unlabelled teleport heuristic.
                // Never mask a labelled warp, a landing or the large-discontinuity backstop.
                bool impulse = hasGravity && !forceVerticalPositionSnap && draw?.InImpulseWindow() == true;
                if (impulse && forcePositionSnap && !returned &&
                    draw!.CanSoftenSnap(currentX - draw.Away(target.Time).X, currentY))
                    forcePositionSnap = false;
                if (pushed && (forcePositionSnap || forceVerticalPositionSnap || jumpLikeMotion))
                {
                    draw!.EndPushes(CombatCounters.PushCut);
                    pushed = false;
                }

                // Predict from the LOCAL receive frame, not by subtracting host/client ftime values.
                double predictedX = target.X;
                double predictedY = target.Y;
                var velocityXPx = ToPredictionPixelsPerFrame(target.Dx);
                var velocityYPx = ToPredictionPixelsPerFrame(target.Dy);
                var receiveFrame = target.ReceivedFrame > 0.0 ? target.ReceivedFrame : GetCurrentFrame(self);
                var elapsed = GetCurrentFrame(self) - receiveFrame;
                double ahead = 0;
                // Without the B21 rules the 200 ms after a hit aim at the pose itself, as before B57.
                if (!forcePositionSnap && (!impulse || SwitchTable.MobPrediction.Enabled) &&
                    elapsed > 0.0 &&
                    (System.Math.Abs(velocityXPx) > 0.001 || System.Math.Abs(velocityYPx) > 0.001))
                {
                    var maxPrediction = hasGravity
                        ? ClientGroundedMaxPredictionFrames
                        : ClientMaxPredictionFrames;
                    ahead = elapsed = System.Math.Min(elapsed, maxPrediction);
                    predictedX = target.X + velocityXPx * elapsed;

                    // Flyers always predict Y. Gravity mobs predict Y only during a real jump/leap;
                    // ordinary grounded movement remains controlled by local vanilla collision.
                    if (!hasGravity || jumpLikeMotion)
                        predictedY = target.Y + velocityYPx * elapsed;
                }

                if (forcePositionSnap) draw?.EndRest();
                else if (draw != null && !climbs)
                {
                    var stays = draw.Rest(rests, !hasGravity, currentX - predictedX, currentY - predictedY, target.Time, ahead);
                    predictedX += stays.X;
                    predictedY += stays.Y;
                }

                // The guest's own pushes are on the way to the host, or their first steps are on the way back.
                double ownWay = 0;
                if (pushed)
                {
                    var own = draw!.FollowPushes(target.Time, ahead, predictedX - currentX, predictedY - currentY, target.Dx);
                    predictedX += own.X;
                    predictedY += own.Y;
                    pushed = draw.Pushed;
                    if (networkAttackActive) ownWay = draw.GoesOnWith(target.Dx, target.Time);
                }

                var deltaX = predictedX - currentX;
                var deltaY = predictedY - currentY;
                var distSq = deltaX * deltaX + deltaY * deltaY;
                var hardSnapX = forcePositionSnap ||
                    (!hasGravity &&
                     distSq >= ClientAuthoritativeHardSnapDistancePx * ClientAuthoritativeHardSnapDistancePx);

                var recoverGroundedMobFromBelowFloor =
                    hasGravity && !aside && draw?.Hops != true &&
                    !forceVerticalPositionSnap &&
                    !IsClientVerticalSyncEnabled() &&
                    ShouldRecoverGroundedMobFromBelowHost(
                        target,
                        currentX,
                        currentY,
                        predictedX,
                        predictedY,
                        velocityYPx);

                // Gravity mobs are never placed directly on the host's floor coordinate. Teleports
                // and fall-through recovery place them a little above it, then vanilla gravity/collision
                // performs the final landing. This avoids embedding the client mob in solid tiles.
                var safeGroundedLanding =
                    hasGravity &&
                    (forceVerticalPositionSnap || recoverGroundedMobFromBelowFloor);

                var syncY = !hasGravity ||
                            jumpLikeMotion ||
                            !aside && IsClientVerticalSyncEnabled() ||
                            safeGroundedLanding;
                var hardSnapY = (!hasGravity && hardSnapX) || safeGroundedLanding;

                double lerpedX;
                if (hasGravity && forcePositionSnap)
                {
                    // Teleports are discontinuous in X. Y uses the safe landing path below.
                    lerpedX = predictedX;
                }
                else if (hasGravity)
                {
                    var desiredStep = 0.0;
                    var absDeltaXForGate = System.Math.Abs(deltaX);
                    var canCorrectHorizontally =
                        System.Math.Abs(deltaY) <= ClientGroundedMaxVerticalMismatchPx ||
                        jumpLikeMotion ||
                        // Escape hatch: a grounded mob whose vertical mismatch normally blocks
                        // horizontal correction would otherwise FREEZE in X forever when it lands
                        // on a differently-elevated spot (high-BC blink onto another platform).
                        // Once the horizontal error is large, allow X convergence regardless of
                        // the vertical gap — the safe-landing/vertical paths handle Y separately.
                        absDeltaXForGate >= ClientGroundedMaxDirectCorrectionDistancePx;

                    if (canCorrectHorizontally)
                    {
                        var absDeltaX = System.Math.Abs(deltaX);
                        if (absDeltaX <= ClientGroundedMaxDirectCorrectionDistancePx)
                        {
                            var groundedAlphaCeiling = System.Math.Max(MobConvergence.GroundAlphaCeiling, interpolationAlpha);
                            var distanceAlpha = System.Math.Min(
                                0.35 + absDeltaX / (PixelsPerCase * 8.0),
                                groundedAlphaCeiling);
                            var maxStep = ClientMobDraw.GroundStepLimit(absDeltaX, velocityXPx, impulse,
                                jumpLikeMotion || preserveLocalMotion);
                            desiredStep = absDeltaX < 0.20
                                ? 0.0
                                : System.Math.Clamp(deltaX * distanceAlpha, -maxStep, maxStep);
                        }
                        else
                        {
                            var maxStep = absDeltaX >= ClientGroundedEmergencyDriftDistancePx
                                ? ClientGroundedEmergencyDriftCorrectionPxPerFrame
                                : ClientGroundedLargeDriftCorrectionPxPerFrame;
                            desiredStep = System.Math.Clamp(deltaX, -maxStep, maxStep);
                        }
                    }

                    lerpedX = currentX + desiredStep;
                }
                else
                {
                    lerpedX = hardSnapX
                        ? predictedX
                        : currentX + deltaX * interpolationAlpha;
                }

                var lerpedY = currentY;
                if (syncY)
                {
                    lerpedY = safeGroundedLanding
                        ? predictedY - ClientGroundedSafeLandingLiftPx
                        : (hardSnapY ? predictedY : currentY + deltaY * interpolationAlpha);
                    if (hasGravity) lerpedY = FootY(StopAtFloor(self, lerpedX, lerpedY, target.Y));
                }
                if (climbs)
                {
                    (lerpedX, lerpedY) = draw!.ClimbTo(currentX, currentY, predictedX, target.Y);
                    lerpedY = FootY(lerpedY);
                    syncY = true;
                }

                bool positioned = false;
                try
                {
                    if (syncY)
                        self.setPosPixel(lerpedX, lerpedY);
                    else
                        SetWorldXKeepingY(self, lerpedX);

                    positioned = true;
                }
                catch
                {
                    draw?.Cut();
                    if (self.spr != null)
                    {
                        self.spr.x = lerpedX;
                        if (syncY)
                            self.spr.y = lerpedY;
                    }
                }

                if (jumpLikeMotion)
                {
                    TryAlignClientJumpMotion(self, target, predictedY);
                }
                else if (climbs)
                {
                    try
                    {
                        self.dx = self.dy = self.bdx = self.bdy = 0;
                        self.fallStartY = lerpedY;
                    }
                    catch (Exception) { /* a proxy build without one of them */ }
                }
                else if (!rests)
                {
                    ApplyClientReplicaVelocityHints(
                        self,
                        target,
                        hasGravity,
                        syncY,
                        preserveLocalMotion,
                        safeGroundedLanding,
                        pushed,
                        ownWay,
                        deltaX,
                        deltaY,
                        lerpedY);
                }

                if (positioned && draw != null)
                {
                    bool placed = forcePositionSnap || forceVerticalPositionSnap || hardSnapX;
                    draw.FinishStep(in start, jumpLikeMotion ? GetWorldX(self) : lerpedX,
                        jumpLikeMotion ? GetWorldY(self) : lerpedY,
                        placed, preserveLocalMotion, safeGroundedLanding, boss: false);
                }
            }

            if (target.ForcePositionSnap || forceVerticalPositionSnap)
                ClearClientForcePositionSnapAfterApply(self, target);

            var responsiveDir = ComputeResponsiveFacingDir(self, target);
            if (responsiveDir != 0)
                self.dir = responsiveDir;
        }

        private static bool ApplyAuthoritativeBossTransform(Mob boss, ClientMobState target, bool hops, out bool placed, out bool safeGroundedLanding)
        {
            placed = safeGroundedLanding = false;
            if (boss == null)
                return false;

            var hasGravity = true;
            try { hasGravity = boss.hasGravity; } catch { }
            var networkAttackActive = IsClientNetworkAttackActive(boss);
            var jumpLikeMotion =
                hasGravity &&
                (IsJumpLikeAnimPayload(target.AnimPayload) ||
                 (networkAttackActive &&
                  double.IsFinite(target.Dy) &&
                  System.Math.Abs(target.Dy) > ClientJumpVelocityEpsilon));
            safeGroundedLanding =
                hasGravity &&
                (target.ForcePositionSnap || target.ForceVerticalPositionSnap);
            var syncVerticalPosition = !hasGravity || jumpLikeMotion || safeGroundedLanding;

            var currentX = GetWorldX(boss);
            var currentY = GetWorldY(boss);
            var predictedX = target.X;
            var predictedY = target.Y;
            var velocityXPx = ToPredictionPixelsPerFrame(target.Dx);
            var velocityYPx = ToPredictionPixelsPerFrame(target.Dy);
            var receiveFrame = target.ReceivedFrame > 0.0 ? target.ReceivedFrame : GetCurrentFrame(boss);
            var elapsed = System.Math.Clamp(
                GetCurrentFrame(boss) - receiveFrame,
                0.0,
                ClientBossMaxPredictionFrames);

            if (!target.ForcePositionSnap && elapsed > 0.0)
            {
                predictedX += velocityXPx * elapsed;
                if (syncVerticalPosition)
                    predictedY += velocityYPx * elapsed;
            }

            // The boss path intentionally keeps ordinary grounded Y movement under vanilla
            // collision. Unlike regular mobs, however, it previously had no recovery when that
            // local replica lost floor contact. Concierge could therefore continue falling forever
            // while the host remained safely landed. Recover upward only after the host is stable;
            // never push a boss down or interrupt a real host jump/fall. A boss that has stood a floor
            // above the host's standing one comes in with both snap flags instead (LeftOnAnotherFloor).
            var recoverGroundedBossFromBelowFloor =
                hasGravity &&
                !jumpLikeMotion && !hops &&
                !target.ForceVerticalPositionSnap &&
                ShouldRecoverGroundedMobFromBelowHost(
                    target,
                    currentX,
                    currentY,
                    predictedX,
                    predictedY,
                    velocityYPx);
            safeGroundedLanding =
                hasGravity &&
                (target.ForcePositionSnap ||
                 target.ForceVerticalPositionSnap ||
                 recoverGroundedBossFromBelowFloor);
            syncVerticalPosition = !hasGravity || jumpLikeMotion || safeGroundedLanding;

            var deltaX = predictedX - currentX;
            var deltaY = predictedY - currentY;
            var hardSnap = target.ForcePositionSnap ||
                           target.ForceVerticalPositionSnap ||
                           deltaX * deltaX + (syncVerticalPosition ? deltaY * deltaY : 0.0) >=
                           ClientBossHardSnapDistancePx * ClientBossHardSnapDistancePx;
            placed = hardSnap;
            var alpha = System.Math.Max(ClientBossMinimumInterpolationAlpha, GetClientInterpolationAlpha());
            var nextX = hardSnap ? predictedX : currentX + deltaX * alpha;
            var nextY = currentY;
            if (safeGroundedLanding)
                nextY = predictedY - ClientGroundedSafeLandingLiftPx;
            else if (syncVerticalPosition)
                nextY = hardSnap ? predictedY : currentY + deltaY * alpha;
            if (hasGravity && syncVerticalPosition) nextY = FootY(StopAtFloor(boss, nextX, nextY, target.Y));

            bool positioned = false;
            try
            {
                if (syncVerticalPosition)
                    boss.setPosPixel(nextX, nextY);
                else
                    SetWorldXKeepingY(boss, nextX);
                positioned = true;
            }
            catch
            {
                try
                {
                    if (boss.spr != null)
                    {
                        boss.spr.x = nextX;
                        if (syncVerticalPosition)
                            boss.spr.y = nextY;
                    }
                }
                catch
                {
                }
            }

            // While a host-selected native attack is active, keep the host velocity phase on the
            // replica. Boss scripts such as Hand of the King's leaps use velocity/collision to
            // transition into landing and cleanup states. Grounded vertical physics remain local;
            // repeatedly zeroing gravity was what left walking bosses hovering above the floor.
            try
            {
                if (IsClientNetworkAttackActive(boss))
                {
                    boss.dx = double.IsFinite(target.Dx)
                        ? System.Math.Clamp(target.Dx, -ClientBossVisualVelocityMaxRawMagnitude, ClientBossVisualVelocityMaxRawMagnitude)
                        : 0.0;
                    if (syncVerticalPosition)
                    {
                        boss.dy = double.IsFinite(target.Dy)
                            ? System.Math.Clamp(target.Dy, -ClientBossVisualVelocityMaxRawMagnitude, ClientBossVisualVelocityMaxRawMagnitude)
                            : 0.0;
                        boss.bdy = 0;
                    }
                }
                else
                {
                    boss.dx = 0;
                    if (!hasGravity)
                    {
                        boss.dy = 0;
                        boss.bdy = 0;
                        boss.fallStartY = nextY;
                    }
                    else if (safeGroundedLanding)
                    {
                        // Start slightly above the authoritative floor and let vanilla collision
                        // perform the landing. Re-zeroing gravity every client frame was the cause
                        // of grounded bosses hovering instead of walking on the arena floor.
                        boss.dy = 0;
                        boss.bdy = 0;
                        boss.fallStartY = nextY;
                    }
                }

                boss.bdx = 0;
            }
            catch
            {
            }

            if (target.ForcePositionSnap || target.ForceVerticalPositionSnap)
                ClearClientForcePositionSnapAfterApply(boss, target);

            var responsiveDir = ComputeResponsiveFacingDir(boss, target);
            if (responsiveDir != 0)
                boss.dir = responsiveDir;
            return positioned;
        }

        private static void ApplyClientReplicaVelocityHints(
            Mob mob,
            ClientMobState target,
            bool hasGravity,
            bool syncY,
            bool preserveLocalMotion,
            bool safeGroundedLanding,
            bool pushed,
            double ownWay,
            double deltaX,
            double deltaY,
            double appliedY)
        {
            if (mob == null)
                return;

            try
            {
                var hostDx = double.IsFinite(target.Dx)
                    ? System.Math.Clamp(target.Dx, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude)
                    : 0.0;
                var localDx = mob.dx + mob.bdx;

                // An own push plays by itself. The host's velocity can already contain it, so only the correction brings
                // what the host's enemy does besides. A leap that has withstood the strike is faster than any correction, and it goes on.
                if (pushed && System.Math.Abs(ownWay) > ClientJumpVelocityEpsilon)
                {
                    if (!(System.Math.Abs(mob.dx - ownWay) <= 0.15)) mob.dx = ownWay;
                }
                else if (pushed)
                {
                    if (!preserveLocalMotion || System.Math.Abs(deltaX) >= ClientGroundedMaxCorrectionPxPerFrame) mob.dx = 0;
                }
                // During a host-selected native action, keep small local phase differences so the
                // animation/skill can finish naturally. Correct meaningful divergence immediately.
                else if (!preserveLocalMotion ||
                    System.Math.Abs(deltaX) >= ClientGroundedMaxCorrectionPxPerFrame ||
                    System.Math.Abs(localDx - hostDx) > 0.50)
                {
                    mob.dx = hostDx;
                    mob.bdx = 0;
                }

                if (!hasGravity && syncY)
                {
                    var hostDy = double.IsFinite(target.Dy)
                        ? System.Math.Clamp(target.Dy, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude)
                        : 0.0;
                    var localDy = mob.dy + mob.bdy;
                    if (pushed)
                    {
                        if (!preserveLocalMotion || System.Math.Abs(deltaY) >= ClientGroundedMaxCorrectionPxPerFrame) mob.dy = 0;
                    }
                    else if (!preserveLocalMotion ||
                        System.Math.Abs(deltaY) >= ClientGroundedMaxCorrectionPxPerFrame ||
                        System.Math.Abs(localDy - hostDy) > 0.50)
                    {
                        mob.dy = hostDy;
                        mob.bdy = 0;
                    }
                }
                else if (safeGroundedLanding)
                {
                    // Teleport/fall recovery starts just above the authoritative floor and lets
                    // vanilla collision perform the final landing instead of forcing Y every frame.
                    mob.dy = 0;
                    mob.bdy = 0;
                    mob.fallStartY = appliedY;
                }
            }
            catch
            {
                // Position convergence above is sufficient if optional velocity fields differ in a proxy build.
            }
        }

        private static void TryAlignClientJumpMotion(
            Mob mob,
            ClientMobState target,
            double predictedHostY)
        {
            if (mob == null || !double.IsFinite(predictedHostY))
                return;

            try
            {
                var currentX = GetWorldX(mob);
                var currentY = GetWorldY(mob);
                var belowHost = currentY - predictedHostY;

                // Upward-only positional phase repair. Never move a jumping mob down through a floor.
                if (belowHost >= ClientJumpPhaseBelowHostRecoveryPx &&
                    belowHost <= PixelsPerCase * 5.0)
                {
                    var lift = System.Math.Min(
                        belowHost - ClientGroundedSafeLandingLiftPx,
                        ClientJumpPhaseUpwardCorrectionPxPerFrame);
                    if (lift > 0.0)
                        mob.setPosPixel(currentX, currentY - lift);
                }
            }
            catch
            {
                // Velocity alignment below can still repair the next jump phase.
            }

            try
            {
                var hostDx = double.IsFinite(target.Dx)
                    ? System.Math.Clamp(target.Dx, -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude)
                    : 0.0;
                var hostDy = double.IsFinite(target.Dy)
                    ? System.Math.Clamp(target.Dy, -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude)
                    : 0.0;

                var localDx = mob.dx + mob.bdx;
                var localDy = mob.dy + mob.bdy;

                if (System.Math.Abs(hostDx) > ClientJumpVelocityEpsilon &&
                    (System.Math.Sign(localDx) != System.Math.Sign(hostDx) ||
                     System.Math.Abs(localDx - hostDx) > 0.15))
                {
                    mob.dx = hostDx;
                    mob.bdx = 0;
                }

                if (System.Math.Abs(hostDy) > ClientJumpVelocityEpsilon &&
                    (System.Math.Sign(localDy) != System.Math.Sign(hostDy) ||
                     System.Math.Abs(localDy - hostDy) > 0.12))
                {
                    mob.dy = hostDy;
                    mob.bdy = 0;
                }
            }
            catch
            {
                // Keep the local vanilla jump if optional velocity fields are unavailable.
            }
        }

        private static void ClearClientForcePositionSnapAfterApply(Mob mob, ClientMobState applied)
        {
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(mob, out var current) ||
                    (!current.ForcePositionSnap && !current.ForceVerticalPositionSnap) ||
                    current.ReceivedFrame != applied.ReceivedFrame)
                {
                    return;
                }

                clientMobTargets[mob] = new ClientMobState(
                    current.X,
                    current.Y,
                    current.Dir,
                    current.Life,
                    current.MaxLife,
                    current.AnimPayload,
                    current.StatePayload,
                    current.Time,
                    current.Dx,
                    current.Dy,
                    current.ReceivedFrame,
                    forcePositionSnap: false,
                    forceVerticalPositionSnap: false);
            }
        }



        private static bool ShouldRecoverGroundedMobFromBelowHost(
            ClientMobState target,
            double currentX,
            double currentY,
            double predictedX,
            double predictedY,
            double hostVelocityYPx)
        {
            if (target.Life <= 0 ||
                !double.IsFinite(currentX) || !double.IsFinite(currentY) ||
                !double.IsFinite(predictedX) || !double.IsFinite(predictedY) ||
                !double.IsFinite(hostVelocityYPx))
            {
                return false;
            }

            // Dead Cells Y grows downward. Recover only when the client mob has dropped well below
            // the host's authoritative resting position. Never use this path to push a mob downward.
            var belowHostPx = currentY - predictedY;
            if (belowHostPx < ClientGroundedBelowHostRecoveryDistancePx)
                return false;

            if (System.Math.Abs(predictedX - currentX) > ClientGroundedBelowHostRecoveryMaxHorizontalDriftPx)
                return false;

            // Wait until the host has effectively landed. This avoids fighting legitimate vanilla
            // falls, jumps, drop attacks, and knock-backs.
            return System.Math.Abs(hostVelocityYPx) <= ClientGroundedBelowHostRecoveryMaxHostVerticalSpeedPx * MobConvergence.SpeedScale;
        }

        private static double ToPredictionPixelsPerFrame(double velocity)
        {
            if (!double.IsFinite(velocity))
                return 0.0;

            // HostSend transmits dx + bdx and dy + bdy in cases per fixed step, and the prediction counts ftime units.
            // Magnitude does not select a different unit on this build.
            if (TwinCells.Platform.SwitchTable.MobPrediction.Enabled)
                return System.Math.Clamp(velocity, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude) *
                    (PixelsPerCase / MobConvergence.FtimePerFixedStep);

            // Keep the entire old path for the campaign control.
            return System.Math.Abs(velocity) <= 1.5
                ? velocity * PixelsPerCase
                : velocity;
        }

        private static bool ShouldPreserveClientAttackMotion(Mob mob)
        {
            if (mob == null)
                return false;

            if (HasLocalQueuedOrChargingSkill(mob))
                return true;

            try
            {
                var motion =
                    System.Math.Abs(mob.dx) +
                    System.Math.Abs(mob.bdx) +
                    System.Math.Abs(mob.dy) +
                    System.Math.Abs(mob.bdy);
                return motion > 0.02;
            }
            catch
            {
                return false;
            }
        }

        internal static bool ShouldProcessClientVisualState(Mob mob)
        {
            if (mob == null)
                return false;
            if (BossSyncHelpers.IsBossMob(mob))
            {
                // A dead or dying boss belongs entirely to its native death sequence; forcing
                // host visuals onto it can hold the victory cinematic's end conditions hostage.
                bool dyingBoss;
                try { dyingBoss = mob.destroyed || mob.life <= 0; }
                catch { dyingBoss = true; }
                if (dyingBoss)
                    return false;

                // While a boss-intro cinematic runs locally, the cine script owns the boss.
                // Interpolating/snapping it to the host's live fight position (the Hand of the
                // King WALKS IN during his intro) or forcing host anims makes the cine's end
                // conditions unreachable — letterboxed camera and control lock for the whole
                // fight. Life sync is applied before this gate, so HP truth still flows during
                // the cinematic; full visual sync resumes the frame the cine ends.
                return !ModEntry.IsLocalBossIntroCineActive();
            }
            if (HasValidLivingPlayerCombatTarget(mob))
                return true;
            if (IsClientNetworkAttackActive(mob))
                return true;

            if (TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent))
            {
                if (isOnScreen || !isOutOfGame || onScreenRecent > 0.0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Client-side: mark the mob dead and defer the vanilla death to the mob's OWN update
        /// cycle (<see cref="TryRunPendingCulledMobDeath"/> in postUpdate). The original mod never
        /// calls onDie() from a network apply; a death half-executed outside the mob's update is
        /// corrupted state that the level-transition render trips on (Null access .groupName with
        /// every mod scene object provably removed). Deferral keeps the ghost-mob cleanup while
        /// restoring vanilla death timing. Returns true when deferred (always, for valid mobs).
        /// </summary>
        internal static bool TryDeferCulledClientMobDeath(Mob mob)
        {
            if (mob == null)
                return false;
            if (IsHost(LobbySession.NetRef))
                return false;

            if (RetireFinishedCounterpart(mob)) return true;

            // Only defer truly culled/sleeping mobs. Visible or locally awake mobs can run the
            // authoritative death immediately; deferring those is what created 0-HP frozen ghosts
            // on the client after the host had already removed the enemy.
            if (!IsMobCulledLocally(mob))
                return false;

            if (SwitchTable.KillPending.Enabled) KillPending.Defer(mob);
            NativeChildren.Leaving(mob);
            try { mob.life = 0; } catch { }
            lock (Sync)
            {
                s_pendingCulledMobDeaths.Add(mob);
                if (!s_pendingCulledMobDeathFirstFrame.ContainsKey(mob))
                    s_pendingCulledMobDeathFirstFrame[mob] = GetCurrentFrame(mob);
            }
            return true;
        }

        /// <summary>
        /// Called from Hook_Mob_postUpdate (client branch). A mob reaching postUpdate is being
        /// simulated by vanilla, so its state is initialized and the deferred death is now safe.
        /// Returns true when this mob's deferred death was executed this frame.
        /// </summary>
        internal static bool TryRunPendingCulledMobDeath(Mob mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                if (s_pendingCulledMobDeaths.Count == 0 || !s_pendingCulledMobDeaths.Contains(mob))
                    return false;
            }

            // Reaching postUpdate is not proof of initialization if vanilla also ticks culled
            // mobs; require the mob to actually be awake before running the vanilla death.
            if (IsMobCulledLocally(mob))
                return false;

            lock (Sync)
            {
                s_pendingCulledMobDeaths.Remove(mob);
                s_pendingCulledMobDeathFirstFrame.Remove(mob);
            }

            try
            {
                if (NativeDeathCompleted(mob))
                    return true;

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
            }
            catch
            {
                try
                {
                    mob.isOutOfGame = true;
                    mob.isOnScreen = false;
                }
                catch
                {
                }
            }

            return true;
        }

        private static void ApplyAuthoritativeLifeState(Mob mob, int targetLife, int targetMaxLife)
        {
            if (mob == null) return;
            if (SwitchTable.KillPending.Enabled && KillPending.Hold(mob)) return;
            // B19 can accept HP while keeping an older pose. Start the window
            // during the live STATE drain, even if the next fixed step is late.
            if (consumingLiveClientStates)
                lock (Sync) ClientMobDraw.Find(mob)?.ObserveHealth(targetLife);
            if (targetLife <= 0)
            {
                if (IsClient(LobbySession.NetRef))
                    lock (Sync) ForgetClientHitStateLocked(mob);
                if (NativeDeathCompleted(mob)) return;
            }

            if (targetMaxLife > 0 && mob.maxLife != targetMaxLife)
            {
                mob.maxLife = targetMaxLife;
                TwinCells.Difficulty.CoopDifficultyHooks.RefreshClientLifeBar(mob, targetMaxLife);
            }

            var clampedLife = targetLife;
            if (mob.maxLife > 0)
                clampedLife = System.Math.Clamp(clampedLife, 0, mob.maxLife);
            else if (clampedLife < 0)
                clampedLife = 0;

            var currentLife = mob.life;
            if (mob is dc.en.mob.boss.giant.HandBase hand && IsClient(LobbySession.NetRef))
                GiantHands.Observe(hand, targetLife, targetMaxLife);
            if (clampedLife > 0 && IsClient(LobbySession.NetRef))
                clampedLife = ClientLifeForWrite(mob, clampedLife);

            if (currentLife == clampedLife)
            {
                // Host may report life=0 after the local client already lost the HP bar but never ran
                // the death/despawn branch. Force that branch once for non-boss mobs so rune elites and
                // normal mobs do not stay as invisible/unkillable ghosts.
                if (clampedLife <= 0 && !BossSyncHelpers.IsBossMob(mob))
                    ForceNonBossAuthoritativeDeath(mob);
                else if (clampedLife <= 0)
                    MarkClientBossAuthoritativeZeroLife(mob);
                return;
            }

            var wasAlive = currentLife > 0;
            mob.life = clampedLife;

            if (mob.life > 0 && BossSyncHelpers.IsBossMob(mob))
            {
                // Positive authoritative HP means the encounter continues (multi-phase rebuild):
                // cancel any pending zero-life force-death before granting the presentation lease.
                ClearClientBossAuthoritativeZeroLife(mob);
                MarkClientBossPresentationLease(mob);
            }

            if (mob.life <= 0 && wasAlive)
            {
                if (BossSyncHelpers.IsBossMob(mob))
                {
                    // The MOBDIE packet remains the preferred completion path; the watchdog only
                    // steps in if that packet never resolves within the grace window.
                    MarkClientBossAuthoritativeZeroLife(mob);
                    return;
                }

                if (TryDeferCulledClientMobDeath(mob))
                    return;

                try
                {
                    if (!mob.destroyed)
                    {
                        RunWithAuthoritativeClientMobDie(mob, () =>
                        {
                            RunWithSuppressedMobDieSend(() =>
                            {
                                mob.life = 0;
                                mob.onDie();
                            });
                        });
                    }

                    var animManager = GetMobAnimManager(mob);
                    if (animManager?.stack != null)
                    {
                        while (animManager.stack.length > 0)
                            animManager.stack.pop();
                    }
                }
                catch
                {
                }
            }
        }


        private static void ForceNonBossAuthoritativeDeath(Mob mob)
        {
            if (mob == null)
                return;

            try
            {
                if (mob.destroyed)
                    return;
            }
            catch
            {
            }

            if (TryDeferCulledClientMobDeath(mob))
                return;

            try
            {
                TryWakeMobForForcedSimulation(mob);
                RunWithAuthoritativeClientMobDie(mob, () =>
                {
                    RunWithSuppressedMobDieSend(() =>
                    {
                        mob.life = 0;
                        mob.onDie();
                    });
                });
            }
            catch
            {
                try
                {
                    mob.isOutOfGame = true;
                    mob.isOnScreen = false;
                }
                catch
                {
                }
            }
        }

        private static void ApplyClientAnimationStateBeforeUpdate(Mob self)
        {
            // Mob.postUpdate has just recomputed native bar and sprite visibility.
            if (SwitchTable.KillPending.Enabled && KillPending.Hold(self)) return;
            // The host's enemy has begun this animation, an attack for example, before it could know of the guest's stun or freeze.
            if (GuestStrikes.Controls(self)) return;
            ClientMobState target;
            var shouldApplyAnimThisFrame = true;
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(self, out target))
                    return;

                shouldApplyAnimThisFrame = ShouldApplyClientAnimationForFrameLocked(self);
            }

            // While a boss-intro cinematic is running locally, the cine script owns the boss.
            // Forcing the host's (already-fighting) animation payload onto it here kept the
            // intro from ever reaching its end conditions — letterbox and control lock held
            // forever for the second player into the arena (reported on Death). Sync resumes
            // on the first frame after the cine ends.
            bool boss = BossSyncHelpers.IsBossMob(self);
            if (boss && ModEntry.IsLocalBossIntroCineActive())
                return;

            if (!ShouldProcessClientVisualState(self))
                return;

            var responsiveDir = ComputeResponsiveFacingDir(self, target);
            if (responsiveDir != 0)
                self.dir = responsiveDir;

            if (HasLocalQueuedOrChargingSkill(self))
                return;

            // Ordinary mobs keep their local queued attack animation until it completes. Bosses
            // continue accepting host animation transitions during the presentation lease so
            // multi-stage attacks and phase-specific telegraphs do not freeze on an earlier frame.
            if (!boss && IsClientNetworkAttackActive(self))
                return;

            if (!shouldApplyAnimThisFrame)
                return;

            if (boss)
            {
                // Native phase changes can replace the sprite under an identical payload.
                // Always reconcile the live animation, even when no lease renewal is due.
                var result = ApplyBossAnimPayloadForce(self, target.AnimPayload);
                BossCallbacks.Observe(self, in target, result);
            }
            else
                ApplyAnimPayload(self, target.AnimPayload);
        }

        private static bool ShouldApplyClientAnimationForFrameLocked(Mob mob)
        {
            if (mob == null)
                return true;

            try
            {
                var level = mob._level ?? currentLevel;
                if (level == null)
                    return true;

                var frame = level.ftime;
                if (clientLastAnimationApplyFrameByMob.TryGetValue(mob, out var lastFrame) &&
                    lastFrame == frame)
                {
                    return false;
                }

                clientLastAnimationApplyFrameByMob[mob] = frame;
                return true;
            }
            catch
            {
                return true;
            }
        }

        private static bool ApplyAnimPayload(Mob mob, string? payload)
        {
            if (mob == null || mob.life <= 0 || mob.destroyed)
                return false;

            var safePayload = payload ?? string.Empty;
            
            lock (Sync)
            {
                if (clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!TryGetParsedAnimPayloadCached(safePayload, out var parsed))
                return false;

            var spr = mob.spr;
            if (spr == null)
                return false;

            var animManager = GetMobAnimManager(mob);
            if (animManager == null)
                return false;

            try
            {
                var top = GetTopAnimInstance(animManager);
                var currentGroup = top?.group?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(currentGroup))
                    currentGroup = spr.groupName?.ToString() ?? string.Empty;

                if (!string.Equals(currentGroup, parsed.Group, StringComparison.Ordinal))
                {
                    // A host anim name the local lib does not contain (lib swapped mid-transition,
                    // different asset variant) must be skipped, not handed to slib to throw on.
                    if (!SpriteHasAnimGroup(spr, parsed.Group))
                        return false;

                    var cue = ReadClientAnimCue(mob, safePayload);
                    var played = animManager.play(parsed.Group.AsHaxeString(), null, null);
                    if (cue.Loops)
                        played.loop(null);
                    top = GetPlayedAnimInstance(animManager);
                    HostClipPlayed(mob, top);
                    SeekClientAnim(top, in cue);
                }

                if (top != null)
                {
                    if (top.reverse != parsed.Reverse)
                        top.reverse = parsed.Reverse;
                    if (System.Math.Abs(top.speed - parsed.Speed) > ClientAnimSpeedEpsilon)
                        top.speed = parsed.Speed;
                }
            }
            catch
            {
                return false;
            }

            // Cache only after the sprite and animation manager accepted the payload. Boss and
            // helper proxies can receive their first host snapshot before native graphics finish
            // initialization; caching that failed attempt permanently hid later phase animations.
            lock (Sync)
                clientLastAppliedAnimPayloadByMob[mob] = safePayload;

            return true;
        }
    }
}
