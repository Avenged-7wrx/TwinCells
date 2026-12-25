using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using dc.en;
using TwinCells.Diagnostics;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    // The guest's own pushes on a replica, until the host's poses contain them (docs/design/combat-authority.md, B57). The
    // replica plays a push at once and natively. The correction aims at the host's pose plus what the replica has played
    // since the step that this pose shows. So nothing pulls it back, and nothing plays twice. Game thread only.
    // This folder sorts behind RegistryCore, so the closure that OptClient binds keeps its name.
    public partial class MobsSynchronization
    {
        private sealed partial class ClientMobDraw
        {
            private const int MaxPushes = 16, TrailSteps = 32, MaxSteps = 120;
            // Entity.updatePositionXY (#949). A class with a friction of its own leaves a small error to the correction.
            private const double FrictionX = .82, FrictionY = .94, Still = .01;
            private const double DonePx = .5, FarPx = 96;

            [InlineArray(TrailSteps)]
            private struct Trail { private float first; }

            private struct Push
            {
                internal long Strike;   // its number in GuestStrikes, or 0 until the frame ends
                internal long Host;     // the host's level clock at its last fixed step before the push, x1024. -1 is unknown
                internal int Steps;     // the fixed steps that the replica has played
                internal int Skip;      // the steps of the flight that had passed when this push came out of it
                internal bool Fresh;    // it began inside the step that runs now, which no longer moves by it
                internal bool Halted;   // the game has set the velocity to zero
                internal bool Blocked;  // the enemy has blocked the strike, so it goes on with what it does
                internal double Ax, Ay; // the velocity that it began with, in cells per fixed step
                internal double Vx, Vy; // what is left of it
                internal double X, Y;   // how far it has really moved the replica
                internal Trail Xs, Ys;  // the same after each of the last steps
                internal double Before; // the horizontal velocity of the host's enemy without this push
                internal long Seen;     // the host's clock when it began, as far as the poses have told by then
                internal long At;       // the step of the replica in front of it, see played
                internal long Down;     // the step that has brought it down to the ground. -1 is still in the air
            }

            private static readonly List<ClientMobDraw> pushing = new();
            private Push[] pushes = [];
            private int pushCount;
            private bool flyer, inStep;
            // Gravity shares the vertical way of an enemy with its pushes. So this is all of it since the first of them began:
            // now, after each of the last steps, the number of the steps and how many of the last ones have not moved it.
            private double height;
            private Trail heights;
            private long played;
            private int still;
            // How much later the host has applied the last push, on the same clock. Once around the link, more or less.
            private static long s_lag = long.MaxValue / 2;

            internal static bool AnyPush => pushing.Count != 0;
            internal bool Pushed => pushCount != 0;

            private void Open(long strike, double vx, double vy, double hostDx, double age, long host, int skip)
            {
                if (!(Math.Abs(vx) >= Still || Math.Abs(vy) >= Still)) return;
                flyer = !mob.hasGravity;
                bool thrown = !flyer && Math.Abs(vy) >= Still;
                if (pushCount != 0)
                {
                    ref var last = ref pushes[pushCount - 1];
                    if (last.Strike == strike && last.Steps == 0 && last.Skip == skip && !last.Halted)
                    {
                        last.Ax = last.Vx += vx;
                        last.Ay = last.Vy += vy;
                        if (thrown) last.Down = -1;
                        return;
                    }
                }
                if (pushCount == MaxPushes) Remove(0, CombatCounters.PushCut);
                if (pushCount == pushes.Length) Array.Resize(ref pushes, Math.Max(2, 2 * pushCount));
                if (pushCount == 0)
                {
                    pushing.Add(this);
                    (height, played, still) = (0, 0, 0);
                }
                pushes[pushCount] = new()
                {
                    Strike = strike, Host = host, Skip = skip, Ax = vx, Ay = vy, Vx = vx, Vy = vy, Fresh = inStep,
                    Before = hostDx - Contained(Ticks(HostFrame)), Seen = Ticks(HostFrame + age), At = played + (inStep ? 1 : 0), Down = thrown ? -1 : 0
                };
                pushCount++;
            }

            // hostDx is the velocity in the newest pose, and age is how long ago that pose has come.
            internal void Open(long strike, double vx, double vy, double hostDx, double age) => Open(strike, vx, vy, hostDx, age, -1, 0);

            // The push that has just begun comes from a strike that the enemy has blocked.
            internal void Withstood(long strike)
            {
                if (pushCount != 0 && pushes[pushCount - 1].Strike == strike) pushes[pushCount - 1].Blocked = true;
            }

            // The horizontal velocity that the host's enemy has besides the pushes in this pose, if none of them comes from a strike that has hit.
            internal double GoesOnWith(double hostDx, double frame)
            {
                if (flyer || !double.IsFinite(hostDx)) return 0;
                for (int i = 0; i < pushCount; i++)
                    if (!pushes[i].Blocked) return 0;
                return pushCount == 0 ? 0 : Math.Clamp(hostDx - Contained(Ticks(frame)), -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude);
            }

            // The thrown enemy has hit a wall or another enemy, and the game bumps one of them. The host's enemy gets there
            // after as many steps, so this push belongs to the same strike.
            internal void Spread(ClientMobDraw thrown, double vx, double vy)
            {
                ref var flight = ref thrown.pushes[thrown.pushCount - 1];
                Open(flight.Strike, vx, vy, 0, 0, flight.Host, flight.Skip + flight.Steps + (thrown.inStep ? 1 : 0));
            }

            // Before a new bump. Entity.cancelVelocities can have ended the earlier ones.
            internal void Halt(double bx, double by)
            {
                for (int i = 0; i < pushCount; i++)
                {
                    ref var push = ref pushes[i];
                    if (Math.Abs(bx) >= Still) continue;
                    if (flyer && Math.Abs(by) >= Still) continue;
                    // The running step has still moved by it.
                    if (inStep && !push.Fresh) push.Halted = true;
                    else push.Vx = push.Vy = 0;
                }
            }

            private void Remove(int index, PerfCounters.Counter reason)
            {
                reason.Add();
                Array.Copy(pushes, index + 1, pushes, index, --pushCount - index);
                if (pushCount == 0) pushing.Remove(this);
            }

            internal void EndPushes(PerfCounters.Counter reason)
            {
                if (pushCount == 0) return;
                reason.Add(pushCount);
                pushCount = 0;
                pushing.Remove(this);
            }

            internal static void EndAllPushes(PerfCounters.Counter reason)
            {
                for (int i = pushing.Count - 1; i >= 0; i--) pushing[i].EndPushes(reason);
            }

            // What waited in a slot has become this strike. 0 stands for none.
            internal void Name(long strike)
            {
                for (int i = pushCount - 1; i >= 0; i--)
                {
                    if (pushes[i].Strike != 0) continue;
                    if (strike == 0) Remove(i, CombatCounters.PushRefused);
                    else pushes[i].Strike = strike;
                }
            }

            // The host's answer to a strike, or the end of the wait for it.
            internal static void SettlePushes(long strike, bool pushed, ulong time)
            {
                for (int d = pushing.Count - 1; d >= 0; d--)
                {
                    var draw = pushing[d];
                    for (int i = draw.pushCount - 1; i >= 0; i--)
                    {
                        ref var push = ref draw.pushes[i];
                        if (push.Strike != strike) continue;
                        if (!pushed)
                        {
                            draw.Remove(i, CombatCounters.PushRefused);
                            continue;
                        }
                        push.Host = time != 0 ? (long)time : Ticks(draw.HostFrame);
                        if (time != 0 && push.Skip == 0) s_lag = push.Host - push.Seen;
                    }
                }
            }

            // A verdict that had to be sent again comes after the first poses with its push. Without it the replica would keep its
            // lead while the host's enemy catches up. The velocity in such a pose shows the push, and how old it is. A pose that
            // cannot have the push yet shows another one, for example the partner's.
            private void Recognise(long pose, double hostDx)
            {
                for (int i = 0; i < pushCount; i++)
                {
                    ref var push = ref pushes[i];
                    if (push.Host < 0 && push.Skip == 0 && pose - push.Seen > s_lag - StepTicks && Math.Abs(push.Ax) >= .2 && (hostDx - push.Before) / push.Ax is > .5 and var part)
                        push.Host = pose - StepTicks * Math.Clamp((long)Math.Round(Math.Log(part) / Math.Log(FrictionX)), 0, push.Steps);
                    hostDx -= Contained(push, pose);
                }
            }

            // The velocity that the pushes in a pose give the host's enemy.
            private double Contained(long pose)
            {
                double sum = 0;
                for (int i = 0; i < pushCount; i++) sum += Contained(pushes[i], pose);
                return sum;
            }

            private static double Contained(in Push push, long pose) =>
                StepOf(push, pose) is >= 0 and var step ? push.Ax * Math.Pow(FrictionX, step) : 0;

            private static long Ticks(double frame) => (long)Math.Round(frame * 1024);
            private const long StepTicks = (long)(1024 * MobConvergence.FtimePerFixedStep);

            // An enemy that the player has stopped stays where he has stopped it. The host's one walks or leaps on for a round trip,
            // because the strike has to get there first. This is the place of the replica as seen from the host's one.
            private const double RestStepPx = .5, FreeStepPx = 4, RestFarPx = 144;
            private const int LatePoseSteps = 10, ClimbSteps = 30;
            private static bool anyRest;
            private double rest, restUp, standsAt = double.NaN;
            private int latePoses, climb;

            internal void EndRest() { rest = restUp = 0; latePoses = climb = 0; standsAt = double.NaN; }
            internal bool StandsAside => rest != 0 && Stopped(mob);
            internal static bool AnyLead => pushing.Count != 0 || anyRest;

            // How far the replica is away from the host's place because of what the guest has done to it.
            internal (double X, double Y) Away(double frame) => Lead(frame, 0) is var own ? (own.X + rest, own.Y + restUp) : default;

            // Untold: the host does not know of the control yet. Its keyframe with the control can also be ahead of the last poses, in
            // which the enemy still moves.
            internal bool Holds(bool untold, bool moves)
            {
                if (untold) latePoses = LatePoseSteps;
                else if (latePoses == 0 || !Stopped(mob)) return false;
                else latePoses = moves ? latePoses - 1 : 0;
                return true;
            }

            // Gap is the way from the host's place to the replica. Afterwards the two meet: 15 px in a second as long as the enemy
            // stands still, which nobody sees, and 120 px in a second when it moves again, the speed of a run. So the player sees
            // neither a slide in the ice nor a jump. The pushes that he adds meanwhile play on top of it. An enemy on the ground
            // finds its height by itself.
            internal (double X, double Y) Rest(bool holds, bool flies, double gapX, double gapY, double frame, double ahead)
            {
                if (holds)
                {
                    anyRest = true;
                    var own = Lead(frame, ahead);
                    (rest, restUp) = (gapX - own.X, gapY - own.Y);
                    if (!(Length(rest, flies ? restUp : 0) <= RestFarPx)) rest = restUp = 0;
                }
                else if (rest != 0 || restUp != 0)
                {
                    if (!flies) restUp = 0;
                    double length = Length(rest, restUp), step = Stopped(mob) ? RestStepPx : FreeStepPx, keep = length <= step ? 0 : 1 - step / length;
                    rest *= keep;
                    restUp *= keep;
                }
                return (rest, flies ? restUp : 0);
            }
            private static bool Stopped(Mob mob)
            {
                foreach (int affect in CombatRecord.Controls)
                    if (mob.hasAffect(affect)) return true;
                return false;
            }

            // The host's enemy has come to rest on other ground: on a platform, on a ledge or further up a slope. No walk brings the two
            // together, and at its own place the replica would be lifted to that height and fall again until the ice ends. So it makes up
            // for the rest of the leap now, in one go. Both of them stand. The poses tell the one, two steps at one height the other.
            internal bool Climbs(bool rests, bool gravity, double dy, double hostSpeed, double y)
            {
                if (climb == 0)
                {
                    bool stands = y == standsAt;
                    standsAt = y;
                    if (rests || !gravity || rest == 0 || !stands || Math.Abs(hostSpeed) >= Still || !(Math.Abs(dy) >= ClientGroundedBelowHostRecoveryDistancePx)) return false;
                    climb = ClimbSteps;
                }
                return true;
            }

            // Up and then across, or across and then down, so that no edge is in the way. As fast as the correction of a leap. What is left of
            // the way is still the player's doing, and no pose of the host is a warp because of it. Whatever holds the replica up, after a
            // second it is put there.
            internal (double X, double Y) ClimbTo(double x, double y, double toX, double toY)
            {
                const double Step = ClientGroundedLargeDriftCorrectionPxPerFrame;
                double dx = toX - x, dy = toY - y;
                if (--climb == 0 || Math.Abs(dx) + Math.Abs(dy) <= Step)
                {
                    EndRest();
                    return (toX, toY);
                }
                bool up = dy < 0;
                double first = Math.Clamp(up ? dy : dx, -Step, Step), left = Step - Math.Abs(first), second = Math.Clamp(up ? dx : dy, -left, left);
                (x, y) = up ? (x + second, y + first) : (x + first, y + second);
                (rest, restUp) = (x - toX, y - toY);
                return (x, y);
            }

            internal readonly record struct StepStart(ClientMobDraw Draw, double X, double Y, double Dx, double Dy, double Bdx, double Bdy);

            internal StepStart BeginStep()
            {
                inStep = true;
                bool flies = !mob.hasGravity;
                if (flyer && !flies)
                {
                    // The strike has also ended its flight (Bomber #8147, Demon #20023). The host's enemy starts to fall later.
                    for (int i = 0; i < pushCount; i++) pushes[i].Down = -1;
                }
                flyer = flies;
                return new(this, GetWorldX(mob), GetWorldY(mob), mob.dx, mob.dy, mob.bdx, mob.bdy);
            }

            internal void EndStep(in StepStart start)
            {
                inStep = false;
                double rise = GetWorldY(mob) - start.Y;
                double x = Played(GetWorldX(mob) - start.X, start.Dx, start.Bdx), y = flyer ? Played(rise, start.Dy, start.Bdy) : 0;
                height += rise;
                heights[(int)(++played % TrailSteps)] = (float)height;
                still = Math.Abs(rise) < .01 ? still + 1 : 0;
                double vx = 0, vy = 0;
                for (int i = 0; i < pushCount; i++)
                    if (!pushes[i].Fresh) (vx, vy) = (vx + pushes[i].Vx, vy + pushes[i].Vy);
                double keepX = Kept(start.Bdx, vx), keepY = Kept(start.Bdy, vy);
                for (int i = 0; i < pushCount; i++)
                {
                    ref var push = ref pushes[i];
                    if (push.Fresh)
                    {
                        push.Fresh = false;
                        continue;
                    }
                    push.Vx *= keepX;
                    push.Vy *= keepY;
                    push.X += PixelsPerCase * push.Vx * x;
                    push.Y += PixelsPerCase * push.Vy * y;
                    push.Steps++;
                    push.Xs[push.Steps % TrailSteps] = (float)push.X;
                    push.Ys[push.Steps % TrailSteps] = (float)push.Y;
                    (push.Vx, push.Vy) = push.Halted ? (0, 0) : (push.Vx * FrictionX, push.Vy * FrictionY);
                    push.Halted = false;
                    // One step can hardly move at the top of a flight, two cannot.
                    if (push.Down < 0 && still > 1 && played - push.At > 1) push.Down = played - still;
                }
            }

            // How much of its bump velocity the step has really moved the replica. A wall stops it.
            private static double Played(double moved, double own, double bump) =>
                bump == 0 ? 0 : Math.Clamp((moved - PixelsPerCase * own) / (PixelsPerCase * bump), 0, 1);

            // Something else can have taken velocity away since the last step. It never adds to the guest's pushes.
            private static double Kept(double bump, double pushed) => pushed == 0 ? 0 : Math.Clamp(bump / pushed, 0, 1);

            private static double Shown(in Trail trail, int steps, double now, long step) =>
                step <= 0 ? 0 : step >= steps ? now : trail[(int)(Math.Max(step, steps - TrailSteps + 1) % TrailSteps)];

            // The part of one push that a pose of the host does not contain yet.
            private static double Left(in Trail trail, int steps, double now, long step) => now - Shown(trail, steps, now, step);

            // The host's pose also brings the velocity of the push, and the prediction has played it once more.
            private static double Doubled(double began, double friction, long step, double ahead) =>
                step < 0 || ahead <= 0 ? 0 : began * Math.Pow(friction, step) * ahead *
                    (PixelsPerCase / MobConvergence.FtimePerFixedStep * MobConvergence.SpeedScale);

            // The fixed steps after the push that a pose of this clock contains. Less than zero before it.
            private static long StepOf(in Push push, long pose) => push.Host < 0 ? -1 :
                (long)Math.Floor((pose - push.Host + 1) / (double)StepTicks) - push.Skip;

            // The host's enemy has done all of it. At a wall it keeps its velocity a little longer than its way.
            private bool Done(in Push push, long step)
            {
                return step >= 0 && Axis(push.Xs, push.Steps, push.X, push.Ax, FrictionX, step) &&
                    (!flyer || Axis(push.Ys, push.Steps, push.Y, push.Ay, FrictionY, step));

                static bool Axis(in Trail trail, int steps, double now, double began, double friction, long step) =>
                    Math.Abs(Left(trail, steps, now, step)) < DonePx && Math.Abs(Doubled(began, friction, step, 1)) < DonePx;
            }

            internal (double X, double Y) Lead(double frame, double ahead)
            {
                if (pushCount == 0) return default;
                double x = 0, y = 0;
                long pose = Ticks(frame), shown = long.MaxValue;
                for (int i = 0; i < pushCount; i++)
                {
                    ref readonly var push = ref pushes[i];
                    long step = StepOf(push, pose);
                    x += Left(push.Xs, push.Steps, push.X, step) - Doubled(push.Ax, FrictionX, step, ahead);
                    if (flyer) y += Left(push.Ys, push.Steps, push.Y, step) - Doubled(push.Ay, FrictionY, step, ahead);
                    // The pose shows the grounded enemy as the replica was after this step.
                    shown = Math.Min(shown, push.At + Math.Max(step, 0));
                }
                if (!flyer) y = height - (shown <= 0 ? 0 : shown >= played ? height : heights[(int)(Math.Max(shown, played - TrailSteps + 1) % TrailSteps)]);
                return (x, y);
            }

            // Where the correction has to aim, relative to the predicted pose. dx and dy are the way there without the pushes.
            // hostDx is the velocity in the pose.
            internal (double X, double Y) FollowPushes(double frame, double ahead, double dx, double dy, double hostDx)
            {
                long pose = Ticks(frame);
                Recognise(pose, hostDx);
                // Until the host's enemy has landed too, a pose of its flight must not lift the replica. In a combo the newest
                // throw answers for that.
                bool flying = false;
                for (int i = pushCount - 1; i >= 0; i--)
                {
                    ref readonly var push = ref pushes[i];
                    long step = StepOf(push, pose);
                    // The host has told when it pushed, but no pose has come since. Its enemy does not move any more.
                    if (push.Steps > MaxSteps) Remove(i, CombatCounters.PushCut);
                    else if (Done(push, step) && (flying || push.Down >= 0 && push.At + step >= push.Down)) Remove(i, CombatCounters.PushContained);
                    else flying |= step >= 0 && !flyer && Math.Abs(push.Ay) >= Still;
                }
                if (pushCount == 0) return default;
                var own = Lead(frame, ahead);
                double error = Length(dx + own.X, flyer ? dy + own.Y : 0);
                CombatCounters.PushErrPx.Observe(error);
                if (error < FarPx) return own;
                EndPushes(CombatCounters.PushFar);
                return default;
            }
        }

        // ---- what GuestStrikes asks of the replicas ----

        // The own code of an enemy runs. What it bumps then, the host's enemy bumps too. The guest's pets are mobs as well, but
        // only he simulates them. What a subclass does after its base method has returned is missing here (combat-authority.md).
        internal static bool InMobCode => clientNetworkAttackReplayDepth > 0 || s_running != null && IsSyncMob(s_running);
        private static Mob? s_running;

        // Around the native code of a mob. Null keeps what is there.
        private readonly struct MobCode : IDisposable
        {
            private readonly Mob? outer;
            internal MobCode(Mob? mob)
            {
                outer = s_running;
                s_running = mob ?? outer;
            }
            public void Dispose() => s_running = outer;
        }

        internal static double FrameOf(Mob mob) => GetCurrentFrame(mob);

        internal static bool HiddenByKill(Mob mob) => SwitchTable.KillPending.Enabled && KillPending.Hidden(mob);

        internal static bool HasPush(Mob mob) => ClientMobDraw.AnyPush && PushesOf(RegisteredReplica(mob)) is { Pushed: true };

        private static ClientMobDraw? PushesOf(Mob owner)
        {
            lock (Sync) return ClientMobDraw.Find(owner);
        }

        // Nobody sees an enemy that the game does not simulate here. Its push still goes to the host.
        internal static void OpenPush(Mob owner, long strike, double vx, double vy, bool blocked = false)
        {
            if (IsMobCulledLocally(owner)) return;
            ClientMobDraw? draw;
            ClientMobState target;
            lock (Sync)
            {
                draw = ClientMobDraw.Find(owner);
                if (!clientMobTargets.TryGetValue(owner, out target)) return;
            }
            draw?.Open(strike, vx, vy, target.Dx, Math.Max(0, GetCurrentFrame(owner) - target.ReceivedFrame));
            if (blocked) draw?.Withstood(strike);
        }

        internal static void NamePush(Mob owner, long strike)
        {
            if (ClientMobDraw.AnyPush) PushesOf(owner)?.Name(strike);
        }

        internal static void SpreadPush(Mob thrown, Mob owner, double vx, double vy)
        {
            if (!IsMobCulledLocally(owner) && PushesOf(RegisteredReplica(thrown)) is { Pushed: true } flight)
                PushesOf(owner)?.Spread(flight, vx, vy);
        }

        internal static void HaltPushes(Mob owner, double bx, double by)
        {
            if (ClientMobDraw.AnyPush) PushesOf(owner)?.Halt(bx, by);
        }

        internal static void SettlePush(long strike, bool pushed, ulong time) => ClientMobDraw.SettlePushes(strike, pushed, time);

        internal static void CutPushes() => ClientMobDraw.EndAllPushes(CombatCounters.PushCut);

        // The enemy sleeps on this screen, and its replica stands at the host's place.
        internal static void EndRest(Mob mob)
        {
            if (ClientMobDraw.AnyLead) PushesOf(mob)?.EndRest();
        }

        private static (double X, double Y) OwnPushLead(Mob mob, double hostFrame) =>
            ClientMobDraw.AnyLead && ClientMobDraw.Find(mob) is { } draw ? draw.Away(hostFrame) : default;

        // A strike that only pushes. It never waits for the wire: a late push would move the enemy out of nowhere.
        internal static long RecordPush(NetNode net, Mob owner, in StrikeTerms terms) => !CanRecord(net, owner, out int id, out int token) ? 0 :
            GuestStrikes.Record(owner, id, token, GetSyncX(owner), GetSyncY(owner), ClientHitType(owner, id), terms, 0, null);

        internal static bool CanRecord(NetNode net, Mob owner, out int id, out int token)
        {
            token = 0;
            return TryGetMobSyncId(owner, out id) && id > 0 && !BirthIsDead(id) && s_heldClientHitCount == 0 &&
                TryGetCurrentLevelIdentityToken(out token) && GuestStrikes.Ready(net);
        }

        // Two bosses go on behind the method of their base class and bump themselves there: the spin of the Collector (#7689, op 509, in every
        // step) and the evasive jumps of the Hand of the King (#10511, ops 522, 686, 1297 and 1704).
        internal static void Hook_Collector_fixedUpdate(dc.en.mob.boss.Hook_Collector.orig_fixedUpdate orig, dc.en.mob.boss.Collector self)
        {
            using (new MobCode(self)) orig(self);
        }

        internal static void Hook_KingsHand_fixedUpdate(dc.en.mob.boss.Hook_KingsHand.orig_fixedUpdate orig, dc.en.mob.boss.KingsHand self)
        {
            using (new MobCode(self)) orig(self);
        }

        // The native step of a replica. Only here do its own velocities move it.
        private static void RunReplicaStep(Hook_Mob.orig_fixedUpdate orig, Mob mob)
        {
            HoldSpawner(mob);
            var start = ClientMobDraw.AnyPush && PushesOf(mob) is { Pushed: true } draw ? draw.BeginStep() : default;
            using (new MobCode(mob)) orig(mob);
            start.Draw?.EndStep(start);
        }

        // ---- the host's side ----

        // The host's level clock at its last fixed step. Level.accu is the time that has passed since then, so the difference
        // to the clock of a pose tells how many steps that pose contains.
        internal static double StepClock(Mob mob)
        {
            double frame = GetCurrentFrame(mob);
            try
            {
                double rest = (mob._level ?? currentLevel)?.accu ?? 0;
                return rest is > 0 and < MobConvergence.FtimePerFixedStep ? Math.Max(0, frame - rest) : frame;
            }
            catch { return frame; }
        }
    }
}
