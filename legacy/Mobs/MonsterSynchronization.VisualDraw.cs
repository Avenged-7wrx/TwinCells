using System;
using System.Collections.Generic;
using System.Diagnostics;
using dc.en;
using dc.libs.heaps.slib;
using dc.hxsl;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;
using TwinCells.Diagnostics;
using TwinCells.Platform;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        internal struct MobDrawCounters
        {
            public long Warps, BeginVisits, EaseSpaceMismatches;
            public long ContactSpends, SkillSpends;
            public double ContactSpendMaxPx, SkillSpendMaxPx;
            public long ArmedOverflowCount, BossArmedOverflowCount, FreeOverflowCount, FloorLifts, FloorOverflowCount;
            public double ArmedOverflowMaxPx, BossArmedOverflowMaxPx, FreeOverflowMaxPx, FloorOverflowMaxPx;
        }

        private enum DrawClearReason { Contact, Skill }

        // Native motion is eased by Entity.spriteUpdate. Only correction overflow needs a
        // material. The render and cleanup lists reuse links from the accepted target's binding.
        private sealed partial class ClientMobDraw
        {
            private const double EaseBudget = 6;
            private const double FreeLimit = 24;
            private const double DrainSpeed = 165; // world pixels per second
            private const double SettleThreshold = 0.25;
            private const double Epsilon = 1e-9;
            internal static Func<long> Clock = Stopwatch.GetTimestamp;

            private static class SnapCounters
            {
                internal static readonly PerfCounters.Counter Hit = new("hit");
                internal static readonly PerfCounters.Counter Attack = new("attack");
                internal static readonly PerfCounters.Counter Anim = new("anim");
                internal static readonly PerfCounters.Counter Other = new("other");
                // Replicas that had to be lifted above the ground again, because they had fallen through it. A warp is none of these.
                internal static readonly PerfCounters.Counter Floor = new("floor");
                // Replicas that stood a floor above the host's enemy and were put beside it.
                internal static readonly PerfCounters.Counter Down = new("down");
                // Calls for a replica that the game has brought under a second wrapper (KnownReplica).
                internal static readonly PerfCounters.Counter Rewrapped = new("rewrapped");
                internal static void Register() => PerfCounters.Register("SNAP", Hit, Attack, Anim, Other, Floor, Down, Rewrapped);
            }

            static ClientMobDraw() => SnapCounters.Register();

            // Keep event history with the admitted (session, generation, id) binding.
            // A material cut can happen every step and must not rearm the same episode.
            private long lastHit = -1, lastAttack = -1, lastAnim = -1;
            private int hostLife;
            private double attackFrame = double.NaN;
            private string? animation;
            private bool overSnap;
            private double hostX, hostY;
            private bool horizontalSnap;

            internal static double GroundStepLimit(double error, double velocityPx, bool impulse, bool action)
            {
                if (impulse) return ClientGroundedLargeDriftCorrectionPxPerFrame;
                return Math.Clamp(ClientGroundedBaseCorrectionPxPerFrame +
                    MobConvergence.SpeedWeight / MobConvergence.SpeedScale * Math.Abs(velocityPx) + MobConvergence.ErrorWeight * Math.Abs(error),
                    ClientGroundedBaseCorrectionPxPerFrame,
                    action ? ClientGroundedLargeDriftCorrectionPxPerFrame : MobConvergence.GroundLimitPx);
            }

            // ClientReceive tests the farther of the live and previous target positions.
            // Require both distances to be below the teleport backstop.
            private static bool BelowBackstop(double dx, double dy) =>
                dx * dx + dy * dy < ClientTeleportUnlabelledMagnitudeSnapDistancePx * ClientTeleportUnlabelledMagnitudeSnapDistancePx;

            internal bool CanSoftenSnap(double x, double y)
            {
                if (!horizontalSnap || Math.Abs(hostY - y) > ClientGroundedMaxVerticalMismatchPx ||
                    !BelowBackstop(hostX - x, hostY - y)) return false;

                // Count this fixed step and those strictly before expiry. A fresh MOVE
                // can reflag the live gap at >= 96 px even if the host hasn't moved.
                const double FixedStepsPerSecond = 30;
                long remaining = Stopwatch.Frequency * MobConvergence.ImpulseMs / 1000 - (Clock() - lastHit);
                double steps = Math.Ceiling(remaining * FixedStepsPerSecond / Stopwatch.Frequency);
                return steps > 0 && Math.Abs(hostX - x) < ClientTeleportHorizontalSnapDistancePx +
                    steps * ClientGroundedLargeDriftCorrectionPxPerFrame;
            }

            internal void ObserveHealth(int life)
            {
                // On 112, a newer STATE can supersede HIT in the same drain. Track
                // accepted host loss once, independently of the guest's HP floor.
                if (life <= 0)
                {
                    lastHit = lastAttack = lastAnim = -1;
                    animation = null;
                    attackFrame = double.NaN;
                    overSnap = false;
                    EndPushes(CombatCounters.PushCut);
                }
                else if (life < hostLife) lastHit = Clock();
                hostLife = life;
            }

            internal bool InImpulseWindow()
            {
                if (lastHit < 0) return false;
                long age = Clock() - lastHit;
                if (age >= 0 && age < Stopwatch.Frequency * MobConvergence.ImpulseMs / 1000) return true;
                lastHit = -1;
                return false;
            }

            internal void ObserveAttack(double frame)
            {
                if (double.IsFinite(frame) && frame != attackFrame) lastAttack = Clock();
                attackFrame = frame;
            }

            private static ReadOnlySpan<char> Group(string payload)
            {
                int end = payload.IndexOf('~');
                return end < 0 ? payload.AsSpan() : payload.AsSpan(0, end);
            }

            private void ObserveAnimation(string? payload)
            {
                if (string.IsNullOrEmpty(payload) || ReferenceEquals(payload, animation)) return;
                if (animation != null && !Group(animation).SequenceEqual(Group(payload))) lastAnim = Clock();
                animation = payload;
            }

            private static bool Recent(long now, long stamp) =>
                stamp >= 0 && now >= stamp && now - stamp <= Stopwatch.Frequency * MobConvergence.AttributionMs / 1000;

            // Guest-only signal: correction relative to native motion, before visual
            // easing. The paired scorer additionally has the host's render trajectory.
            internal void ObserveCorrection(double squared)
            {
                bool over = squared >= MobConvergence.SnapPx * MobConvergence.SnapPx;
                if (over && !overSnap)
                {
                    long now = Clock();
                    var counter = Recent(now, lastHit) ? SnapCounters.Hit :
                        Recent(now, lastAttack) ? SnapCounters.Attack : Recent(now, lastAnim) ? SnapCounters.Anim : SnapCounters.Other;
                    counter.Add();
                }
                overSnap = over;
            }

            private readonly Mob mob;
            private readonly NetNode? session;
            private readonly int generation, syncId;
            internal double HostFrame { get; private set; }
            private bool queued;
            private long lastDraw;
            private double ox, oy, floorY, landingY;
            private bool fallingToFloor;
            private int contactSteps;
            private long warpSeq;
            private enum EaseSpace { Unknown, Pending, Ok, Off }
            private EaseSpace easeState;
            private double kx, ky;
            private ClientMobDraw? next, restoreNext;
            private HSprite? body;
            private dc.h2d.Object? bodyParent;
            private HSprite? materialOwner;
            private ShaderList? material;
            private ShaderList? admittedHead;
            private dc.hl.types.ArrayDyn? parameters;
            private dc.h3d.Vector? vertexOffset;
            private bool needsCleanup, poisoned;

            // The part-19 health writer reconstructs the 13-field gameplay target. Visual identity
            // follows registry admission/removal independently, including across such health-only writes.
            private static readonly Dictionary<Mob, ClientMobDraw> bindings = new();
            private static ClientMobDraw? pending, applied;
            private static ClientMobDraw? retryHead, retryTail;
            private static bool rendering;
            private static long lastBegin = long.MinValue;
            private static MobDrawCounters counters;
            private static readonly double[] playerX = new double[1 + NetNode.MaxClientSlots];
            private static readonly double[] playerY = new double[1 + NetNode.MaxClientSlots];
            private static int playerCount, playerToken;
            private static double playerFrame = double.NaN;

            internal readonly struct Origin(double x, double y, double lx, double ly, bool sampled, bool ease)
            {
                internal readonly double X = x, Y = y, LastX = lx, LastY = ly;
                internal readonly bool Sampled = sampled, Ease = ease;
            }

            internal readonly struct Step(double vx, double vy, double x, double y, double nativeY,
                double eased, bool warp, bool armedIn, bool floorLift, bool boss)
            {
                internal readonly double Vx = vx, Vy = vy, X = x, Y = y, NativeY = nativeY, Eased = eased;
                internal readonly bool Warp = warp, ArmedIn = armedIn, FloorLift = floorLift, Boss = boss;
                internal bool SafePlacement { get; init; }
            }

            private ClientMobDraw(Mob mob, int generation, int syncId)
            {
                this.mob = mob;
                session = LobbySession.NetRef;
                this.generation = generation;
                this.syncId = syncId;
            }

            internal static ClientMobDraw? Find(Mob mob) => bindings.TryGetValue(mob, out var draw) ? draw : null;

            internal static void Forget(Mob mob)
            {
                if (!bindings.Remove(mob, out var draw)) return;
                draw.Cut();
                draw.EndPushes(CombatCounters.PushCut);
            }

            internal static void Accept(Mob mob, int generation, int syncId,
                double hostFrame, int life)
            {
                var previous = Find(mob);
                bool same = previous != null && previous.generation == generation && previous.syncId == syncId &&
                    ReferenceEquals(previous.session, LobbySession.NetRef);
                var draw = same ? previous! : new ClientMobDraw(mob, generation, syncId);
                if (!same)
                {
                    if (previous != null) draw.warpSeq = previous.warpSeq;
                    previous?.Cut();
                    previous?.EndPushes(CombatCounters.PushCut);
                    bindings[mob] = draw;
                }
                draw.HostFrame = hostFrame;
                if (!same || !consumingLiveClientStates) draw.ObserveHealth(life);
                draw.horizontalSnap = false;
                if (life > 0 && clientMobTargets.TryGetValue(mob, out var target))
                {
                    draw.horizontalSnap = same && target.ForcePositionSnap && !target.ForceVerticalPositionSnap &&
                        BelowBackstop(target.X - draw.hostX, target.Y - draw.hostY) &&
                        !IsTeleportLikeAnimPayload(target.AnimPayload);
                    draw.hostX = target.X;
                    draw.hostY = target.Y;
                    draw.ObserveHeight(target.Time, target.Y, target.Dy);
                    draw.ObserveAnimation(target.AnimPayload);
                }
                if (life <= 0 || !double.IsFinite(hostFrame) || hostFrame <= 0 ||
                    ((draw.HasOffset || draw.needsCleanup) && !draw.Visible()))
                    draw.Cut();
            }

            private bool HasOffset => ox != 0 || oy != 0 || landingY > 0;

            internal void Cut()
            {
                admittedHead = null;
                ox = oy = floorY = landingY = 0;
                contactSteps = 0;
                lastDraw = 0;
                // RenderContext can still use this node's compiled parameter slot on a redraw.
                if (needsCleanup) ClearOffset();
            }

            private bool Visible()
            {
                try
                {
                    return !mob.destroyed && mob.life > 0 && !mob.onDieDone && mob.isOnScreen &&
                        !mob.isOutOfGame && !mob.lastOutOfGame && mob.visible && !mob.hidden;
                }
                catch { return false; }
            }

            internal Origin Snapshot(double x, double y)
            {
                try
                {
                    // Both types override the sprite target slots. BoilerRoom also reads lastSpr for its UI.
                    var ease = mob is not (dc.en.mob.BoilerRoom or dc.en.mob.S_LilStaphy) &&
                        mob.easeSpritePos && mob.spr != null;
                    return new Origin(x, y, mob.lastSprX, mob.lastSprY, sampled: true, ease: ease);
                }
                catch { return new Origin(x, y, 0, 0, sampled: false, ease: false); }
            }

            private void CheckEaseSpace(double x, double y)
            {
                double offsetX = mob.lastSprX - x, offsetY = mob.lastSprY - y;
                if (easeState == EaseSpace.Unknown)
                {
                    kx = offsetX;
                    ky = offsetY;
                    easeState = EaseSpace.Pending;
                }
                else if (Math.Abs(offsetX - kx) <= 0.01 && Math.Abs(offsetY - ky) <= 0.01)
                {
                    easeState = EaseSpace.Ok;
                }
                else
                {
                    easeState = EaseSpace.Off;
                    if (++counters.EaseSpaceMismatches == 1)
                    {
                        try { Serilog.Log.Warning("[TwinCells] Mob sprite easing slots disagree for {MobType}", mob.GetType().FullName); }
                        catch { }
                    }
                }
            }

            internal void FinishStep(in Origin start, double x, double y, bool placed, bool armedIn, bool safeLanding, bool boss)
            {
                try
                {
                    double cx = x - start.X, cy = y - start.Y;
                    if (!double.IsFinite(cx) || !double.IsFinite(cy)) { Cut(); return; }
                    double correctionSq = cx * cx + cy * cy;
                    ObserveCorrection(correctionSq);
                    bool warp = placed && correctionSq >= 48 * 48;
                    bool safePlacement = placed && safeLanding;
                    if (safeLanding && !placed) SnapCounters.Floor.Add();
                    if (start.Ease && !warp && easeState is EaseSpace.Unknown or EaseSpace.Pending)
                        CheckEaseSpace(x, y);

                    double nx = start.X - (start.LastX - kx);
                    double ny = start.Y - (start.LastY - ky);
                    double nativeY = start.Sampled && double.IsFinite(ny) ? ny : 0;
                    double ex = 0, ey = 0, eased = 0;
                    if (start.Ease && easeState == EaseSpace.Ok && !warp && nx * nx + ny * ny <= 96 * 96)
                    {
                        // Spend the ease budget on the real correction. The carrier covers the landing lift.
                        double visualY = cy;
                        if (safePlacement)
                            visualY += ClientGroundedSafeLandingLiftPx - FloorAfterFall(nativeY);
                        double correction = Length(cx, visualY);
                        eased = Math.Min(correction, EaseBudget);
                        double scale = correction > EaseBudget ? EaseBudget / correction : 1;
                        ex = cx * scale;
                        ey = visualY * scale;
                        if (Math.Abs(nx + ex) > Epsilon) mob.lastSprX = start.LastX + cx - ex;
                        if (Math.Abs(ny + ey) > Epsilon) mob.lastSprY = start.LastY + cy - ey;
                    }
                    Settle(new Step(cx - ex, cy - ey, x, y, nativeY,
                        eased, warp, armedIn, safeLanding && !placed, boss) { SafePlacement = safePlacement });
                }
                catch { Cut(); }
            }

            internal void Settle(in Step step)
            {
                if (step.Warp)
                {
                    warpSeq = ++counters.Warps;
                    ox = oy = floorY = landingY = 0;
                    if (needsCleanup) ClearOffset();
                    if (!step.SafePlacement) return;
                }

                bool latched = contactSteps > 0;
                if (latched && !step.Warp) contactSteps--;
                if (floorY > 0)
                {
                    fallingToFloor = step.NativeY > 0;
                    floorY = FloorAfterFall(step.NativeY);
                }
                else if (landingY > 0)
                {
                    oy -= landingY;
                    landingY = 0;
                }
                bool hadOffset = HasOffset;
                if (!hadOffset && !step.SafePlacement && Math.Abs(step.Vx) <= Epsilon && Math.Abs(step.Vy) <= Epsilon)
                {
                    floorY = 0;
                    return;
                }

                bool armed = !step.Warp && (step.ArmedIn || latched || NearPlayer(step.X, step.Y, step.Boss ? 312 : 264));
                bool alive = !poisoned && lastBegin != long.MinValue &&
                    Clock() - lastBegin <= Stopwatch.Frequency / 4;
                double lift = step.SafePlacement && alive ? ClientGroundedSafeLandingLiftPx : 0;
                // Clamp correction in floor space while a safe placement has a separate Y carrier.
                double priorLift = lift > 0 && landingY == 0 ? Math.Clamp(oy, 0, floorY) : landingY;
                double carriedLift = !alive || step.FloorLift ? 0 : step.SafePlacement ? lift : landingY;
                double limit = !alive ? 0 : Math.Max(Length(ox, oy - priorLift), armed ? EaseBudget - step.Eased : FreeLimit);
                double proposedX = step.Warp ? 0 : ox - step.Vx;
                double proposedY = step.Warp ? 0 : oy - step.Vy - carriedLift;
                double proposedLength = Length(proposedX, proposedY);
                if (step.FloorLift && alive)
                {
                    double floorLimit = ClientGroundedSafeLandingLiftPx + (armed ? EaseBudget : FreeLimit);
                    ox = Math.Clamp(proposedX, -limit, limit);
                    oy = Math.Clamp(proposedY, -floorLimit, floorLimit);
                    floorY = ClientGroundedSafeLandingLiftPx;
                    fallingToFloor = false;
                    counters.FloorLifts++;
                }
                else
                {
                    double scale = proposedLength > limit ? limit / proposedLength : 1;
                    ox = proposedX * scale;
                    oy = proposedY * scale;
                }

                double remaining = Length(ox, oy);
                double shown = proposedLength - remaining;
                if (shown > SettleThreshold) CountOverflow(in step, armed, shown);
                if (lift > 0)
                {
                    floorY = lift;
                    fallingToFloor = false;
                }
                oy += carriedLift;
                landingY = carriedLift;
                if (remaining <= SettleThreshold && landingY <= SettleThreshold)
                {
                    ox = oy = floorY = landingY = 0;
                    if (needsCleanup) ClearOffset();
                    return;
                }
                if (hadOffset) return;

                try
                {
                    if (!Visible() || (body = mob.spr) == null) { Cut(); return; }
                    bodyParent = body.parent;
                    admittedHead = body.shaders;
                    if (!shadersStarted || !MaterialCache.Allows(admittedHead)) { Cut(); return; }
                    material ??= CreateMaterial();
                    lastDraw = 0;
                    if (!queued)
                    {
                        next = pending;
                        pending = this;
                        queued = true;
                    }
                }
                catch { Cut(); }
            }

            private static double Length(double x, double y) => Math.Sqrt(x * x + y * y);

            private double FloorAfterFall(double nativeY) => Math.Max(0, floorY - Math.Max(0, nativeY));

            private static void CountOverflow(in Step step, bool armed, double shown)
            {
                if (step.FloorLift) Count(ref counters.FloorOverflowCount, ref counters.FloorOverflowMaxPx, shown);
                else if (!armed) Count(ref counters.FreeOverflowCount, ref counters.FreeOverflowMaxPx, shown);
                else if (step.Boss) Count(ref counters.BossArmedOverflowCount, ref counters.BossArmedOverflowMaxPx, shown);
                else Count(ref counters.ArmedOverflowCount, ref counters.ArmedOverflowMaxPx, shown);
            }

            private static void Count(ref long count, ref double maximum, double amount)
            {
                count++;
                maximum = Math.Max(maximum, amount);
            }

            private bool NearPlayer(double x, double y, double radius)
            {
                double frame = GetCurrentFrame(mob);
                if (playerToken != s_levelIdentityToken || playerFrame != frame)
                {
                    playerToken = s_levelIdentityToken;
                    playerFrame = frame;
                    playerCount = 0;
                    CachePlayer(ModEntry.me);
                    var clients = ModEntry.clients;
                    if (clients != null)
                        for (int i = 0; i < clients.Length && playerCount < playerX.Length; i++)
                            CachePlayer(clients[i]);
                }
                for (int i = 0; i < playerCount; i++)
                {
                    double dx = x - playerX[i], dy = y - playerY[i];
                    if (dx * dx + dy * dy <= radius * radius) return true;
                }
                return false;
            }

            private static void CachePlayer(dc.Entity? player)
            {
                try
                {
                    if (player == null || player.destroyed) return;
                    playerX[playerCount] = GetWorldX(player);
                    playerY[playerCount] = GetWorldY(player);
                    playerCount++;
                }
                catch { }
            }

            internal void Clear(DrawClearReason reason)
            {
                lastAttack = Clock();
                double kept = landingY > 0 ? landingY : Math.Clamp(oy, 0, floorY);
                double spent = landingY > 0 ? Length(ox, oy - landingY) : Length(ox, oy) - kept;
                ox = 0;
                oy = kept;
                contactSteps = 2;
                if (needsCleanup)
                {
                    try
                    {
                        if (kept == 0 || !WriteUniform(0, kept)) ClearOffset();
                    }
                    catch { ClearOffset(); }
                }
                if (spent <= 0) return;
                if (reason == DrawClearReason.Contact)
                    Count(ref counters.ContactSpends, ref counters.ContactSpendMaxPx, spent);
                else
                    Count(ref counters.SkillSpends, ref counters.SkillSpendMaxPx, spent);
            }

            private bool Present(long now, ref ParentTransform transform)
            {
                var sprite = mob.spr;
                if (sprite == null || sprite.destroyed || !sprite.visible ||
                    !ReferenceEquals(sprite, body) || !ReferenceEquals(sprite.parent, bodyParent)) return false;
                double dt = lastDraw == 0 ? 0 : Math.Clamp((now - lastDraw) / (double)Stopwatch.Frequency, 0, 0.05);
                lastDraw = now;
                // A teleport's artificial lift follows the native landing phase. Drain correction
                // overflow independently so holding the Y compensation cannot stall the X carrier.
                double heldY = landingY > 0 && fallingToFloor
                    ? Math.Clamp(GetWorldY(mob) + floorY - sprite.y, 0, landingY) : landingY;
                double y = oy - landingY;
                double magnitude = Length(ox, y);
                double remaining = magnitude - DrainSpeed * dt;
                if (landingY == 0 && floorY > 0 && fallingToFloor && oy > 0)
                {
                    // While descending, the sprite still draws from the previous fixed pose.
                    // Keep enough of the current offset to cover that phase, without growing it.
                    double neededY = Math.Clamp(GetWorldY(mob) + floorY - EaseBudget - sprite.y, 0, oy);
                    remaining = Math.Max(remaining, magnitude * neededY / oy);
                }
                if (remaining <= SettleThreshold && heldY <= SettleThreshold) return false;
                double scale = remaining > SettleThreshold ? remaining / magnitude : 0;
                ox *= scale;
                oy = y * scale + heldY;
                landingY = heldY;
                return !needsCleanup && PrepareMaterial(sprite, ox, oy, ref transform);
            }

            internal static void Begin(long now)
            {
                lastBegin = now;
                if (applied != null) End();
                RetryCleanup();
                rendering = true;
                if (watchingFrames) SeeFrame();
                // This scene produces the loading image. Gameplay may still be on screen.
                // Keep the corrections queued for the first ordinary render after the swap.
                if (pending == null || MaterialCache.PresentingCover) return;
                // A queued draw can keep its admitted sprite head across disconnect.
                // Every carrier needs the link verifier, including that unchanged head.
                bool client = shadersStarted && MaterialCache.Guarding && IsClient(LobbySession.NetRef);
                ParentTransform transform = default;
                ClientMobDraw? keep = null;
                while (pending != null)
                {
                    counters.BeginVisits++;
                    var draw = pending;
                    pending = draw.next;
                    draw.next = null;
                    draw.queued = false;
                    try
                    {
                        if (!draw.HasOffset) continue;
                        if (!client || !draw.StillBound() || !draw.Visible() || !draw.Present(now, ref transform))
                        {
                            draw.Cut();
                            continue;
                        }
                        draw.next = keep;
                        keep = draw;
                        draw.queued = true;
                    }
                    catch { draw.Cut(); }
                }
                pending = keep;
            }

            private bool StillBound()
            {
                return ReferenceEquals(session, LobbySession.NetRef) && generation == s_levelIdentityToken &&
                    clientMobTargets.TryGetValue(mob, out var target) &&
                    ReferenceEquals(Find(mob), this) && target.Time == HostFrame && target.Life > 0 &&
                    TrackedMobAliasCache.MapKeys.Read(MobToId, mob, out int id) && id == syncId &&
                    TrackedMobAliasCache.MapKeys.Read(IdToMob, id, out var owner) && ReferenceEquals(owner, mob);
            }

            // Compiled HxSL ShaderData. Both pinned Base2d programs construct absolutePosition
            // in __init__ and project it in vertex. The body's private material adds (dx,dy,0,0)
            // between those operations. Scene sync, bounds and native callbacks keep the real matrix.
            // @param var mobDrawOffset : Vec4; var absolutePosition : Vec4;
            // function __init__vertex() { absolutePosition = absolutePosition + mobDrawOffset; }
            private const string VertexProgram =
                "oy4:namey25:TwinCells.MobVertexOffsety4:varsaoR0y13:mobDrawOffsety2:idi-1y4:kindjy12:hxsl.VarKind:2:0y4:typejy9:hxsl.Type:5:2i4jy12:hxsl.VecType:1:0g" +
                "oR0y16:absolutePositionR4i-2R5jR6:4:0R7r5goR0y14:__init__vertexR4i-3R5jR6:6:0R7jR8:14:1aoy3:retjR8:0:0y4:argsahghgh" +
                "y4:funsaoR12r12R5jy17:hxsl.FunctionKind:2:0y3:refr8y4:exproy1:poy3:minzy3:maxi1y4:filey18:MobVertexOffset.hxgy1:tr12y1:ejy13:hxsl.TExprDef:4:1" +
                "aoR18r19R23r5R24jR25:5:3jy16:haxe.macro.Binop:4:0oR18r19R23r5R24jR25:1:1r6goR18r19R23r5R24jR25:5:3jR26:0:0oR18r19R23r5R24jR25:1:1r6goR18r19R23r5R24jR25:1:1r2ggghgR13ahghg";
            private static SharedShader? program;
            private static dc.h3d.Vector? zeroOffset;

            private ShaderList CreateMaterial()
            {
                zeroOffset ??= new dc.h3d.Vector(default, default, default, default) { w = 0 };
                var shader = new DynamicShader(program!);
                vertexOffset = new dc.h3d.Vector(default, default, default, default) { w = 0 };
                // mobDrawOffset is the program's only parameter and occupies values[0].
                parameters = shader.values;
                parameters.setDyn(0, vertexOffset);
                return new ShaderList(shader, null);
            }

            // Begin visits the queue synchronously before entering the native renderer. Mobs in
            // the same layer share a parent. No transform survives that queue visit.
            private struct ParentTransform
            {
                private dc.h2d.Object? previous;
                private double a, b, c, d;
                internal void Apply(dc.h2d.Object? parent, ref double x, ref double y)
                {
                    if (parent == null) return;
                    if (!ReferenceEquals(parent, previous))
                    {
                        previous = null;
                        parent.syncPos();
                        a = parent.matA; b = parent.matB; c = parent.matC; d = parent.matD;
                        previous = parent;
                    }
                    (x, y) = (a * x + c * y, b * x + d * y);
                }
            }

            private bool WriteUniform(double x, double y)
            {
                ParentTransform transform = default;
                return WriteUniform(x, y, ref transform);
            }

            private bool WriteUniform(double x, double y, ref ParentTransform transform)
            {
                transform.Apply(bodyParent, ref x, ref y);
                if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
                // Prepare both axes off-list. Publishing one node exposes the complete uniform.
                vertexOffset!.x = x;
                vertexOffset.y = y;
                return true;
            }

            private bool PrepareMaterial(HSprite sprite, double x, double y, ref ParentTransform transform)
            {
                var head = sprite.shaders;
                // In-place edits are certified again against the actual IDs after native sync.
                if (!ReferenceEquals(head, admittedHead))
                {
                    if (!shadersStarted || !MaterialCache.Allows(head)) return false;
                    admittedHead = head;
                }
                if (material == null) return false;
                if (!WriteUniform(x, y, ref transform)) return false;
                // Same ascending priority order as ShaderList.addSort, reusing our private node.
                ShaderList? previous = null;
                var following = head;
                while (following != null && following.s.priority < 0)
                {
                    previous = following;
                    following = following.next;
                }
                material!.next = following;
                materialOwner = sprite;
                needsCleanup = true;
                restoreNext = applied;
                applied = this;
                if (previous == null) sprite.shaders = material;
                else previous.next = material;
                return true;
            }

            private bool TryClearAxes()
            {
                bool clean = true;
                try { vertexOffset!.x = 0; } catch { clean = false; }
                try { vertexOffset!.y = 0; } catch { clean = false; }
                return clean;
            }

            private void ClearOffset()
            {
                if (TryClearAxes()) return;
                // A cached draw still uploads values[0] from this shader. Replace the entire
                // parameter and leave the original vector for ReleaseMaterial to clear again.
                poisoned = true;
                ox = oy = floorY = landingY = 0;
                try { parameters!.setDyn(0, zeroOffset!); }
                catch { TryClearAxes(); }
            }

            private bool ReleaseMaterial()
            {
                if (materialOwner == null) return true;
                ClearOffset();
                try
                {
                    if (ReferenceEquals(materialOwner.shaders, material))
                        materialOwner.shaders = material!.next;
                    else
                        materialOwner.removeShader(material!.s); // another effect changed the list
                    material!.next = null;
                }
                catch { return false; }
                materialOwner = null;
                return true;
            }

            private void ReleaseOrQueue()
            {
                if (ReleaseMaterial()) { needsCleanup = false; return; }
                ox = oy = floorY = landingY = 0;
                lastDraw = 0;
                if (retryTail == null) retryHead = this;
                else retryTail.restoreNext = this;
                retryTail = this;
            }

            // At most one pending record per call. A persistent fault goes to the back.
            internal static void RetryCleanup()
            {
                if (rendering || retryHead == null) return;
                var draw = retryHead;
                retryHead = draw.restoreNext;
                if (retryHead == null) retryTail = null;
                draw.restoreNext = null;
                draw.ReleaseOrQueue();
            }

            internal static void End()
            {
                rendering = false;
                while (applied != null)
                {
                    var draw = applied;
                    applied = draw.restoreNext;
                    draw.restoreNext = null;
                    draw.ReleaseOrQueue();
                }
            }

            internal static void Reset()
            {
                MobPredictionClock.Current.Cut(LobbySession.NetRef?.MotionNow() ?? Stopwatch.GetTimestamp());
                if (rendering)
                {
                    // A registry reset can run in a draw callback. Keep the applied chain
                    // until the outer render exits, even after the mob bindings are gone.
                    for (var draw = applied; draw != null; draw = draw.restoreNext) draw.Cut();
                }
                else
                {
                    End();
                    var last = retryTail;
                    while (retryHead != null)
                    {
                        bool exhausted = ReferenceEquals(retryHead, last);
                        RetryCleanup();
                        if (exhausted) break;
                    }
                }
                EndAllPushes(CombatCounters.PushCut);
                bindings.Clear();
                pending = null;  // called with clientMobTargets.Clear(); no binding survives this reset
                playerCount = 0;
                playerFrame = double.NaN;
            }

            private static bool shadersStarted;
            private static bool Opaque(dc.h2d.Object? obj) => obj != null && obj.visible && obj.alpha >= 1;
            private static bool Covered(dc.Main main, dc.Boot boot)
            {
                if (rendering || dc.Boot.Class.isInForceRender || !main.isLoading ||
                    !ReferenceEquals(dc.Main.Class.ME, main) || !IsClient(LobbySession.NetRef)) return false;
                return CoverAttached(main, boot);
            }

            private static bool CoverAttached(dc.Main main, dc.Boot boot)
            {
                var scene = boot.s2d;
                var root = main.root;
                var mask = main.mask;
                var loading = main.loading;
                return Opaque(scene) && scene!.parent == null && Opaque(root) && ReferenceEquals(root.parent, scene) &&
                    Opaque(mask) && ReferenceEquals(mask.parent, root) && Opaque(loading) &&
                    ReferenceEquals(loading.parent, mask) && Opaque(loading.bgMask) &&
                    ReferenceEquals(loading.bgMask.parent, loading) && loading.loadingFlow?.visible == true;
            }

            // Main.transition reaches its factory one update after the fade completes. In between, the
            // game renders and presents its own opaque loading frame unless the device skips it. Each
            // outer Boot.render passes Begin, so while the client transition is subscribed, record what the
            // last rendered frame began to draw. Engine.lastTime advances when that render completes and
            // SDL's lastFrame when its swap completes.
            private static bool watchingFrames, frameSeen, frameCovered;
            private static double frameStart;
            internal static void WatchFrames(bool watch)
            {
                watchingFrames = watch;
                frameSeen = frameCovered = false;
            }

            private static void SeeFrame()
            {
                frameSeen = true;
                frameCovered = false;
                try
                {
                    if (dc.Main.Class.ME is not { isLoading: true } main)
                    {
                        MaterialCache.NewScreen();
                        return;
                    }
                    if (dc.Boot.Class.ME is not { } boot || dc.h3d.Engine.Class.CURRENT is not { } engine) return;
                    frameStart = engine.lastTime;
                    frameCovered = CoverAttached(main, boot);
                }
                catch { frameCovered = false; }
            }

            // A forced scene also selects stock programs. Allow it only while the last frame the game
            // rendered drew the opaque cover and SDL presented it. A missed or skipped loading frame
            // leaves the previous gameplay image on screen. With no render observed since the client
            // subscribed, Present's own render-and-swap check decides.
            private static bool CoverPresented(dc.h3d.Engine engine, dc.sdl.Window window) =>
                !frameSeen || frameCovered && engine.lastTime > frameStart && window.lastFrame >= engine.lastTime;

            internal static void NewLoadingScreen() => MaterialCache.NewScreen();
            internal static void RepairShaders(dc.Main main)
            {
                var boot = dc.Boot.Class.ME;
                if (boot == null || !Covered(main, boot)) return;
                shadersStarted = true;
                MaterialCache.AtLoadBoundary(main, boot);
            }
            internal static void UseWait()
            {
                if (shadersStarted && dc.Main.Class.ME is { } main && dc.Boot.Class.ME is { } boot && Covered(main, boot)) MaterialCache.WhileWaiting(boot);
            }
            internal static void ResumeShaders() { WatchFrames(true); if (shadersStarted) MaterialCache.Resume(); }
            internal static void LeaveShaders() { WatchFrames(false); if (shadersStarted) MaterialCache.Leave(); }
            internal static void RetireShaders()
            {
                if (!shadersStarted) return;
                WatchFrames(false);
                // The destination factory has returned a non-game process. The old
                // renderer owns its outgoing scene. Never detach through its proxies.
                EndAllPushes(CombatCounters.PushCut);
                bindings.Clear();
                pending=applied=retryHead=retryTail=null;
                playerCount=0; playerFrame=double.NaN;
                MaterialCache.Leave(retired:true);
                shadersStarted=false;
            }
            internal static void ReportShaders(string phase) { if (shadersStarted) MaterialCache.Report(phase); }
            internal static MobDrawCounters ReadCounters() => counters;

            internal static bool ReadOffset(Mob? mob, out double x, out double y, out long sequence)
            {
                var draw = mob is null ? null : Find(mob);
                x = draw?.ox ?? 0;
                y = draw?.oy ?? 0;
                sequence = draw?.warpSeq ?? 0;
                return draw != null;
            }
        }

        // Keep this member after RegistryCore in source order. OptClient pins
        // the compiler-generated ordinal of IsSyncMobByType.
        private static double PredictionFrame(Mob mob, int generation, long arrival, double host,
            double x, double y, double dy, int life, bool placement)
        {
            double frame = GetCurrentFrame(mob);
            if (!SwitchTable.MobPrediction.Enabled || LobbySession.NetRef is not { IsHost: false } net)
                return frame;

            long tick = net.MotionNow();
            var prediction = MobPredictionClock.Current;
            prediction.ObserveWorld(net, tick);
            if (placement || life <= 0 || arrival <= 0 || IsMobCulledLocally(mob)) return frame;

            bool gravity, paused = false;
            try
            {
                gravity = mob.hasGravity;
                if (SwitchTable.MobPrediction.HostClock)
                    paused = (mob._level ?? currentLevel)?.paused == true;
                // Check the raw pose against the same floor-recovery limits as
                // ClientApply. Only landing candidates need the settings lock.
                if (gravity && Math.Abs(ToPredictionPixelsPerFrame(dy)) <= ClientGroundedBelowHostRecoveryMaxHostVerticalSpeedPx * MobConvergence.SpeedScale &&
                    OwnPushLead(mob, host) is var own &&
                    GetWorldY(mob) - own.Y - y >= ClientGroundedBelowHostRecoveryDistancePx &&
                    Math.Abs(GetWorldX(mob) - own.X - x) <= ClientGroundedBelowHostRecoveryMaxHorizontalDriftPx &&
                    (!IsClientVerticalSyncEnabled() || BossSyncHelpers.IsBossMob(mob)))
                    return frame;
            }
            catch { return frame; }

            double cap = gravity ? ClientGroundedMaxPredictionFrames :
                BossSyncHelpers.IsBossMob(mob) ? ClientBossMaxPredictionFrames : ClientMaxPredictionFrames;
            double age = prediction.Age(arrival, tick, frame, host, generation, paused);
            // Never project through the start of the level. ClientApply treats
            // non-positive receive frames as missing.
            return frame > 0 ? Math.Max(double.Epsilon, frame - Math.Clamp(age, 0, cap)) : frame;
        }

        private static void ClearDrawOffset(Mob mob, DrawClearReason reason)
        {
            ClientMobDraw? draw;
            lock (Sync) draw = ClientMobDraw.Find(KnownReplica(mob));
            draw?.Clear(reason);
        }

        // Read inside the render bracket. A strictly higher stamp marks a new warp for this mob.
        // Zero means no recorded warp in a fresh binding.
        internal static bool TryGetMobDrawOffset(Mob? mob, out double ox, out double oy, out long warpSeq) =>
            ClientMobDraw.ReadOffset(mob, out ox, out oy, out warpSeq);
        internal static MobDrawCounters GetMobDrawCounters() => ClientMobDraw.ReadCounters();
        internal static void BeginMobDraw() => ClientMobDraw.Begin(ClientMobDraw.Clock());
        internal static void EndMobDraw() => ClientMobDraw.End();
    }
}
