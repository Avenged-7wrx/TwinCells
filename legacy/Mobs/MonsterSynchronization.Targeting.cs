using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Mobs.Levelinit;
using Hashlink.Proxy;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;
using TwinCells.Diagnostics;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {
        private static void TrySetNemesisTargetExact(Mob mob, Entity target)
        {
            if (mob == null || target == null)
                return;

            try
            {
                if (ReferenceEquals(mob.nemesisTarget, target))
                    return;
            }
            catch
            {
            }

            if (TryResolveSafeBossNemesisTarget(mob, target, out var safeBossTarget))
                target = safeBossTarget;
            else if (BossSyncHelpers.IsBossMob(mob))
                return;

            System.Threading.Interlocked.Increment(ref forceExactNemesisTargetDepth);
            try
            {
                mob.setNemesisTarget(target);
            }
            catch
            {
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref forceExactNemesisTargetDepth);
            }
        }

        private static void TrySetMobAttackTargetsExact(Mob mob, Entity target, int attackDir = 0, bool forceAttackDir = false)
        {
            if (mob == null || target == null)
                return;

            try
            {
                var mobX = GetWorldX(mob);
                var targetX = GetWorldX(target);
                var targetDir = targetX < mobX ? -1 : targetX > mobX ? 1 : mob.dir;

                if (forceAttackDir)
                {
                    var normalized = NormalizeDir(attackDir);
                    if (normalized != 0)
                        mob.dir = normalized;
                }
                else
                {
                    if (targetDir != 0)
                        mob.dir = targetDir;
                }
            }
            catch
            {
            }

            try
            {
                mob.setAttackTarget(target);
            }
            catch
            {
            }

            TrySetNemesisTargetExact(mob, target);

            if (forceAttackDir)
            {
                try
                {
                    var normalized = NormalizeDir(attackDir);
                    if (normalized != 0)
                        mob.dir = normalized;
                }
                catch
                {
                }
            }
        }

        private static int NormalizeDir(int dir)
        {
            if (dir < 0) return -1;
            if (dir > 0) return 1;
            return 0;
        }

        private static int ComputeResponsiveFacingDir(Mob mob, ClientMobState state)
        {
            if (mob == null)
                return NormalizeDir(state.Dir);

            var netDir = NormalizeDir(state.Dir);
            if (netDir != 0)
                return netDir;

            var currentX = GetWorldX(mob);
            var deltaX = state.X - currentX;
            if (deltaX >= ClientTurnSnapDeltaPx)
                return 1;
            if (deltaX <= -ClientTurnSnapDeltaPx)
                return -1;

            return NormalizeDir(mob.dir);
        }

        private static double GetWorldX(Entity entity)
        {
            return (entity.cx + entity.xr) * PixelsPerCase;
        }

        private static double GetWorldY(Entity entity)
        {
            return (entity.cy + entity.yr) * PixelsPerCase;
        }

        private static double GetSyncX(Entity entity)
        {
            try
            {
                var spr = entity.spr;
                if (spr != null)
                    return spr.x;
            }
            catch
            {
            }

            return GetWorldX(entity);
        }

        private static double GetSyncY(Entity entity)
        {
            try
            {
                var spr = entity.spr;
                if (spr != null)
                    return spr.y;
            }
            catch
            {
            }

            return GetWorldY(entity);
        }

        private static void SetWorldXKeepingY(Mob mob, double worldX)
        {
            if (mob == null)
                return;

            // Update X only and preserve the entity's current Y cell/fraction to avoid
            // disturbing native vertical physics (oldSkill/mid-air states).
            var xCellFloat = worldX / PixelsPerCase;
            var xCase = (int)System.Math.Floor(xCellFloat);
            var xFrac = xCellFloat - xCase;

            if (xFrac < 0.0)
                xFrac = 0.0;
            else if (xFrac > 1.0)
                xFrac = 1.0;

            mob.setPosCase(xCase, mob.cy, xFrac, mob.yr);
        }

        private readonly struct ParsedAnimPayload
        {
            public readonly string Group;
            public readonly bool Reverse;
            public readonly double Speed;

            public ParsedAnimPayload(string group, bool reverse, double speed)
            {
                Group = group ?? string.Empty;
                Reverse = reverse;
                Speed = speed;
            }
        }

        // The last explicit animation of a mob id, on the same host clock as its accepted position frame. A MOBMOVE2 row
        // also says how the clip plays. The three-part text cannot, and ClientMobState keeps the shape part 19 rebuilds.
        private readonly record struct ClientAnimEdge(double Time, string Payload, byte Flags, ushort Frame, bool Reliable)
        {
            // No flags: a reliable state or an old text row. Those have always looped.
            internal bool Loops => (Flags & (MobMoveBinary.Explicit | MobMoveBinary.Loop)) != MobMoveBinary.Explicit;
        }

        private static readonly Dictionary<int, ClientAnimEdge> clientAnimEdges = new(); // guarded by Sync
        private static readonly List<NetNode.MobMoveSnapshot> s_lateMobAnimsScratch = new();

        // MOVE and STATE travel in different classes, so either can come late, and a change can be older than the pose
        // on screen and still be news. Only a newer explicit animation outdates one. A reliable one wins a tie.
        private static bool AcceptClientAnimLocked(int syncId, string? payload, double time, bool reliable, byte flags = 0, ushort frame = 0)
        {
            if (string.IsNullOrEmpty(payload)) return false;
            if (!double.IsFinite(time) || time < 0) time = 0;
            if (clientAnimEdges.TryGetValue(syncId, out var last))
            {
                bool same = string.Equals(last.Payload, payload, StringComparison.Ordinal);
                if (last.Time > 0)
                {
                    if (time == 0 && !reliable || time > 0 && time < last.Time ||
                        time == last.Time && last.Reliable && !reliable && !same)
                    {
                        // The keyframe right behind it can be consumed first. Only this row says how the clip plays.
                        if (same && last.Flags == 0 && flags != 0)
                            clientAnimEdges[syncId] = last with { Flags = flags, Frame = frame };
                        return false;
                    }
                    if (time == 0) time = last.Time;
                    reliable |= time == last.Time && last.Reliable;
                }
                // A state repeats the clip without saying how it plays.
                if (same && flags == 0) (flags, frame) = (last.Flags, last.Frame);
            }
            clientAnimEdges[syncId] = new(time, payload, flags, frame, reliable);
            return true;
        }

        private static ClientAnimEdge ReadClientAnimCue(Mob mob, string payload)
        {
            if (!TryGetMobSyncId(mob, out var syncId)) return default;
            lock (Sync)
                return clientAnimEdges.TryGetValue(syncId, out var edge) &&
                    string.Equals(edge.Payload, payload, StringComparison.Ordinal) ? edge : default;
        }

        // Set the cursor only. AnimManager.setFrame would also run the frame callbacks of the clip.
        private static void SeekClientAnim(AnimInstance? top, in ClientAnimEdge cue)
        {
            if ((cue.Flags & MobMoveBinary.Frame) != 0 && top != null && cue.Frame < (top.frames?.length ?? 0))
                top.animCursor = cue.Frame;
        }

        private static AnimManager? GetMobAnimManager(Mob mob)
        {
            var spr = mob.spr;
            if (spr == null)
                return null;

            try
            {
                return spr._animManager ?? spr.get_anim();
            }
            catch
            {
                return spr._animManager;
            }
        }

        private static AnimInstance? GetTopAnimInstance(AnimManager? animManager)
        {
            var stack = animManager?.stack;
            if (stack == null || stack.length <= 0)
                return null;

            try
            {
                return stack.getDyn(0) as AnimInstance;
            }
            catch
            {
                return null;
            }
        }

        // The clip that play() has just pushed. A registered transition can sit in front of it.
        private static AnimInstance? GetPlayedAnimInstance(AnimManager animManager)
        {
            try { return animManager.stack is { length: > 0 } stack ? stack.getDyn(stack.length - 1) as AnimInstance : null; }
            catch { return null; }
        }

        // Forced repairs with no observation must still read a fresh payload. Keep the
        // single-argument entry point used by HostSend and SessionPrejit.
        private static string BuildAnimPayload(Mob mob) =>
            AnimPayloadKey.Read(mob, default, out _, out _);

        // The payload and MobRef live alongside this key in HostMobObservedState. Removing
        // an observation (last interest, unregister or level reset) also retires its key.
        private readonly struct AnimPayloadKey
        {
            // A live HashlinkObj keeps its native handle rooted. Another Haxe wrapper
            // can share that identity, but a new object at a recycled address cannot.
            private readonly HashlinkObj? sprite, library, topGroup, spriteGroup;
            private readonly bool reverse, useSpriteGroup;
            private readonly double speed;

            private AnimPayloadKey(HashlinkObj? sprite, HashlinkObj? library,
                HashlinkObj? topGroup, HashlinkObj? spriteGroup,
                bool reverse, double speed, bool useSpriteGroup)
            {
                this.sprite = sprite;
                this.library = library;
                this.topGroup = topGroup;
                this.spriteGroup = spriteGroup;
                this.reverse = reverse;
                this.speed = speed;
                this.useSpriteGroup = useSpriteGroup;
            }

            // A non-null proxy without a usable pointer cannot identify a cache entry.
            private static HashlinkObj? Pointer(HaxeProxy.Runtime.HaxeProxyBase? value, ref bool cacheable)
            {
                if (value == null) return null;
                try
                {
                    var owner = value.HashlinkObj;
                    if (owner != null && owner.HashlinkPointer != 0) return owner;
                }
                catch { }
                cacheable = false;
                return null;
            }

            internal static string Read(Mob mob, in HostMobObservedState previous,
                out AnimPayloadKey key, out bool built)
            {
                key = default;
                built = false;
                var spr = mob.spr;
                if (spr == null)
                    return string.Empty;

                dc.String? active = null;
                var reverse = false;
                var speed = 1.0;
                var cacheable = true;
                try
                {
                    var top = GetTopAnimInstance(GetMobAnimManager(mob));
                    if (top != null)
                    {
                        active = top.group;
                        reverse = top.reverse;
                        speed = top.speed;
                    }
                }
                catch
                {
                    // A partial read can still be sent but must never become a cache hit.
                    cacheable = false;
                }

                var sprite = Pointer(spr, ref cacheable);
                var topGroup = Pointer(active, ref cacheable);
                HashlinkObj? library = null;
                try { library = Pointer(spr.lib, ref cacheable); }
                catch { cacheable = false; }

                // play() installs a group string object. A blank top uses the sprite's
                // group, so only that case needs the extra proxy read on a hit.
                ref readonly var old = ref previous.AnimKey;
                dc.String? fallback = null;
                if (cacheable && ReferenceEquals(previous.MobRef, mob) && ReferenceEquals(old.sprite, sprite) &&
                    ReferenceEquals(old.library, library) && ReferenceEquals(old.topGroup, topGroup) &&
                    old.reverse == reverse && old.speed.Equals(speed))
                {
                    if (!old.useSpriteGroup ||
                        (ReferenceEquals(Pointer(fallback = spr.groupName, ref cacheable), old.spriteGroup) && cacheable))
                    {
                        key = old;
                        return previous.AnimPayload;
                    }
                }

                built = true;
                string? group = null;
                try { group = active?.ToString(); }
                catch
                {
                    cacheable = false;
                    reverse = false;
                    speed = 1.0;
                }
                bool useSpriteGroup = string.IsNullOrWhiteSpace(group);
                HashlinkObj? spriteGroup = null;
                if (useSpriteGroup)
                {
                    fallback ??= spr.groupName;
                    group = fallback?.ToString();
                    spriteGroup = Pointer(fallback, ref cacheable);
                }
                if (cacheable)
                    key = new AnimPayloadKey(sprite, library, topGroup, spriteGroup, reverse, speed, useSpriteGroup);
                if (string.IsNullOrWhiteSpace(group))
                    return string.Empty;

                // Compare raw speeds, including NaN. The wire representation falls back to 1 and has the
                // thousandths of MOBANIM2, so a state and a named move carry the same text for one clip.
                speed = speed > 0
                    ? System.Math.Clamp(System.Math.Round(speed, 3, MidpointRounding.ToEven), 0.01, MaxClientAnimPayloadSpeed)
                    : 1.0;
                string encodedGroup;
                try
                {
                    encodedGroup = Uri.EscapeDataString(group);
                }
                catch
                {
                    encodedGroup = group;
                }

                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{encodedGroup}~{(reverse ? 1 : 0)}~{speed:R}");
            }
        }


        private static bool TryParseAnimPayload(string? payload, out ParsedAnimPayload parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(payload))
                return false;

            var parts = payload.Split('~', StringSplitOptions.None);
            if (parts.Length < 3)
                return false;

            var encodedGroup = parts[0];
            string group;
            try
            {
                group = Uri.UnescapeDataString(encodedGroup);
            }
            catch
            {
                group = encodedGroup;
            }

            if (string.IsNullOrWhiteSpace(group))
                return false;

            var hasLegacyFrame = parts.Length >= 4 &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            var reversePart = hasLegacyFrame ? parts[2] : parts[1];
            var speedPart = hasLegacyFrame ? parts[3] : parts[2];

            var reverse = reversePart == "1";
            if (!double.TryParse(speedPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed))
                speed = 1.0;

            parsed = new ParsedAnimPayload(group, reverse, System.Math.Clamp(speed, 0.01, MaxClientAnimPayloadSpeed));
            return true;
        }

        private static bool TryGetParsedAnimPayloadCached(string payload, out ParsedAnimPayload parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(payload))
                return false;

            lock (Sync)
            {
                if (parsedAnimPayloadCache.TryGetValue(payload, out parsed))
                    return true;
            }

            if (!TryParseAnimPayload(payload, out parsed))
                return false;

            lock (Sync)
            {
                if (parsedAnimPayloadCache.Count >= ParsedAnimPayloadCacheLimit)
                    parsedAnimPayloadCache.Clear();

                parsedAnimPayloadCache[payload] = parsed;
            }

            return true;
        }
        
        // Keep new nested types after RegistryCore in compile order. OptClient binds
        // IsSyncMobByType's compiler-generated delegate by ordinal.
        private sealed class TargetWindow
        {
            internal double Last = double.NegativeInfinity;
            internal bool UsedBypass;
        }

        private sealed partial class HostEngagement
        {
            // Scores are local to a short fight. One outstanding request per attacker,
            // timed from its first hit. A switch consumes the request, not the score.
            private const double Lifetime = 2 * MobPredictionClock.FtimeUnitsPerSecond;
            private const double Margin = 1.20;
            private struct Score
            {
                internal int User;
                internal Entity? Actor;
                internal double Damage, LastHit, FirstHit;
                internal bool Pending;

                internal readonly bool Live(double now) =>
                    Actor != null && now >= LastHit && now - LastHit <= Lifetime;
            }

            private sealed class Fight(int id)
            {
                internal readonly int Id = id;
                internal readonly Score[] Guests = new Score[NetNode.MaxClientSlots];
            }

            // Game thread only. Sync protects the registry reads and the priority list.
            private readonly Dictionary<Mob, Fight> fights = new(ReferenceEqualityComparer.Instance);
            private readonly ConditionalWeakTable<Mob, StrongBox<int>> observed = new();

            private static class Probe
            {
                internal static readonly PerfCounters.Counter Hits = new("hits");
                internal static readonly PerfCounters.Counter Switches = new("hitSwitches");
                internal static readonly PerfCounters.Histogram Delay = new("hitSwitchF");
                internal static readonly PerfCounters.Counter Flips = new("flips");
                static Probe() => PerfCounters.Register("MOB_AGGRO", Hits, Switches, Delay, Flips);
            }

            internal void Forget(Mob mob) => fights.Remove(mob);

            internal void PruneLocked(double now, bool remote)
            {
                if (!remote || trackedMobs.Count == 0)
                {
                    count = 0;
                    fights.Clear();
                    return;
                }
                // Host deaths outside the guest hit path also remove the registration.
                // Visit only recent guest victims, never the entire tracked population.
                foreach (var (mob, fight) in fights)
                {
                    bool live = false;
                    if (TrackedMobAliasCache.MapKeys.Read(IdToMob, fight.Id, out var owner) && ReferenceEquals(mob, owner))
                        foreach (ref var row in fight.Guests.AsSpan())
                            if (row.Live(now)) { live = true; break; }
                    if (!live) fights.Remove(mob);
                }
            }

            internal static bool Scripted(Mob mob)
            {
                if (BossPartRoster.IsPart(mob) || BossSyncHelpers.IsBossMob(mob)) return true;
                // Also respect the transient-part watch (e.g. claws and scythes).
                lock (Sync)
                    return s_hasWatchedBossParts && TrackedMobAliasCache.MapKeys.Read(MobToId, mob, out var id)
                        && s_hostBossPartWatch.ContainsKey(id);
            }

            internal void Hit(Mob mob, int user, Entity actor, int damage, Entity? before)
            {
                var net = LobbySession.NetRef;
                if (!IsHost(net) || !ModEntry.TryGetClientIndex(net!.id, user, out int slot) ||
                    ModEntry.clientIds[slot] != user || !IsMobHostileToPlayers(mob) ||
                    NativeDeathCompleted(mob) || Scripted(mob))
                    return;

                int id;
                lock (Sync)
                {
                    if (!TrackedMobAliasCache.MapKeys.Read(MobToId, mob, out id) ||
                        !TrackedMobAliasCache.MapKeys.Read(IdToMob, id, out var owner) || !ReferenceEquals(mob, owner))
                        return;
                    PrioritizeLocked(id, hit: true);
                }
                if (damage <= 0) return;
                if (!fights.TryGetValue(mob, out var fight) || fight.Id != id)
                    fights[mob] = fight = new Fight(id);

                double now = GetCurrentFrame(mob);
                ref var row = ref fight.Guests[slot];
                if (!row.Live(now) || row.User != user || !ReferenceEquals(row.Actor, actor))
                    row = new Score { User = user, Actor = actor };
                row.LastHit = now;
                row.Damage += damage;
                Probe.Hits.Add();
                if (!row.Pending && !ReferenceEquals(before, actor))
                {
                    row.FirstHit = now;
                    row.Pending = true;
                }
                if (before != null) Observe(mob, before, ResolveHostTargetUserId(before, net.id));
                if (row.Pending && TryGetCurrentHostAttackTarget(mob, out var current) && ReferenceEquals(current, actor))
                    Observe(mob, actor, user);
            }

            // Sample actual attack targets after vanilla preUpdate and successful
            // assignments. A dormant mob acquiring its first player is not a flip.
            internal void Observe(Mob mob, Entity? target, int user)
            {
                if (target == null || user <= 0) return;
                var previous = observed.GetOrCreateValue(mob);
                if (previous.Value != 0 && previous.Value != user) Probe.Flips.Add();
                previous.Value = user;
                if (target is not KingSkin || !fights.TryGetValue(mob, out var fight)) return;
                foreach (ref var row in fight.Guests.AsSpan())
                {
                    if (!row.Pending || row.User != user || !ReferenceEquals(row.Actor, target)) continue;
                    row.Pending = false;
                    double now = GetCurrentFrame(mob);
                    if (!row.Live(now)) return;
                    Probe.Switches.Add();
                    Probe.Delay.Observe(now - row.FirstHit);
                }
            }

            // Read only the incumbent's vanilla score. The optional typed accessor is
            // bound once. An unreadable native entry cannot authorize a takeover.
            private static class NativeScore
            {
                internal static readonly Func<MobThreat, double>? Read = typeof(MobThreat)
                    .GetProperty(nameof(MobThreat.score), typeof(double))?.GetMethod?.CreateDelegate<Func<MobThreat, double>>();
            }

            private static double Incumbent(Mob mob, Entity? current)
            {
                if (current == null || current is KingSkin) return 0;
                var list = mob.threatList;
                if (list == null) return 0;
                int size = list.length;
                for (int i = 0; i < size; i++)
                {
                    if (list.getDyn(i) is not MobThreat item || !SameActor(current, item.e)) continue;
                    double value = NativeScore.Read?.Invoke(item) ?? double.NaN;
                    return double.IsFinite(value) ? System.Math.Max(0, value) : double.PositiveInfinity;
                }
                return 0;
            }

            internal Entity? Challenger(Mob mob, Entity? current)
            {
                if (!fights.TryGetValue(mob, out var fight)) return null;
                bool pending = false;
                foreach (ref var entry in fight.Guests.AsSpan())
                    if (entry.Pending) { pending = true; break; }
                if (!pending) return null;
                try
                {
                    if (ModEntry.HasAnyPlayerDownedForCombat() || mob.destroyed || mob.life <= 0 ||
                        !IsEntityOnCurrentCombatIdentity(mob) || Scripted(mob))
                    {
                        Forget(mob);
                        return null;
                    }
                    lock (Sync)
                    {
                        if (!TrackedMobAliasCache.MapKeys.Read(IdToMob, fight.Id, out var owner) || !ReferenceEquals(owner, mob))
                        {
                            Forget(mob);
                            return null;
                        }
                    }
                    double now = GetCurrentFrame(mob);
                    double best = 0, held = 0;
                    Entity? selected = null;
                    foreach (ref var row in fight.Guests.AsSpan())
                    {
                        if (!row.Live(now)) continue;
                        if (ReferenceEquals(row.Actor, current)) held = row.Damage;
                        if (!row.Pending || row.Damage <= best) continue;
                        if (!IsKnownRemoteHitSenderOnHost(LobbySession.NetRef, row.User) ||
                            !ReferenceEquals(ResolveHostPlayerCombatEntity(row.User), row.Actor) ||
                            !IsPreservablePlayerCombatTargetForMob(mob, row.Actor!))
                        {
                            row = default;
                            continue;
                        }
                        if (!IsWithinRangeBox(mob, row.Actor!, HostRemoteActivationRangeXPx, HostRemoteActivationRangeYPx)) continue;
                        selected = row.Actor;
                        best = row.Damage;
                    }
                    // A matching nemesis without an immediate aTarget is not a rival.
                    if (selected == null || ReferenceEquals(selected, current)) return selected;
                    return best > Margin * System.Math.Max(held, Incumbent(mob, current)) ? selected : null;
                }
                catch { return null; }
            }
        }

        private sealed partial class ClientMobDraw
        {
            // Accept replaces this binding on a session, generation or actor/id change.
            // A wire epoch can also change without rebuilding the level or the binding.
            internal NetNode.MobAdmission? BossAdmission;
            internal double BossLoopFrame;
        }

        private static class BossCallbacks
        {
            internal static readonly PerfCounters.Counter Attack = new("attack");
            internal static readonly PerfCounters.Counter Presentation = new("presentation");
            private static readonly PerfCounters.Counter Animation = new("animation");
            private static readonly PerfCounters.Counter Bind = new("bind");
            private static readonly PerfCounters.Counter Loop = new("loop");
            static BossCallbacks() => PerfCounters.Register("BOSS_LEASE", Attack, Presentation, Animation, Bind, Loop);

            internal static void Grant(Mob mob, PerfCounters.Counter cause)
            {
                lock (Sync) clientBossSkillCallbackLeaseMobs.Add(mob);
                cause.Add();
                MarkClientNetworkAttackActive(mob);
            }

            internal static void Observe(Mob mob, in ClientMobState target, BossAnimResult result)
            {
                lock (Sync)
                {
                    if (result == BossAnimResult.Failed)
                    {
                        clientLastAppliedAnimPayloadByMob.Remove(mob);
                        return;
                    }

                    var draw = ClientMobDraw.Find(mob);
                    var admission = LobbySession.NetRef?.GuestAdmission;
                    if (admission == null && draw?.BossAdmission != null) return;
                    bool rebound = draw != null && admission != null && !ReferenceEquals(draw.BossAdmission, admission);
                    if (!clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var previous) ||
                        !ReferenceEquals(previous, target.AnimPayload))
                        clientLastAppliedAnimPayloadByMob[mob] = target.AnimPayload;

                    if (result == BossAnimResult.Unchanged && !rebound && clientBossSkillCallbackLeaseMobs.Contains(mob))
                        return;

                    // An expired, inherited target is not a new cue, even if the native
                    // animator drifted. Require fresh evidence to reopen a matching group.
                    double age = GetCurrentFrame(mob) - target.ReceivedFrame;
                    if (target.Life <= 0 || age >= ClientBossVisualAttackMaxActiveFrames ||
                        (result == BossAnimResult.Unchanged && age >= ClientNetworkAttackMinActiveFrames))
                        return;
                    if (draw != null) draw.BossAdmission = admission;
                }

                Grant(mob, result == BossAnimResult.Changed ? Animation : Bind);
            }

            private static bool SameLoop(string applied, string target)
            {
                if (string.Equals(applied, target, StringComparison.Ordinal)) return true;
                return TryGetParsedAnimPayloadCached(applied, out var a) &&
                    TryGetParsedAnimPayloadCached(target, out var b) &&
                    a.Reverse == b.Reverse && System.Math.Abs(a.Speed - b.Speed) <= ClientAnimSpeedEpsilon &&
                    IsSameAnimVariantFamily(a.Group, b.Group);
            }

            private const double RenewalLeadFrames = 5;

            // Pre-update checks expiry before post-update can apply a new payload. Renew
            // five level frames early (15F normally, 595F for retained motion). A jump
            // across both thresholds gets the same check on the first resumed step.
            internal static bool MaintainLocked(Mob mob, double now, double start, bool motion)
            {
                double limit = motion ? ClientBossVisualAttackMaxActiveFrames : ClientNetworkAttackMinActiveFrames;
                if (now - start < limit - RenewalLeadFrames || !clientBossSkillCallbackLeaseMobs.Contains(mob) ||
                    ClientMobDraw.Find(mob) is not { } draw ||
                    !clientMobTargets.TryGetValue(mob, out var target) || target.Life <= 0 ||
                    now - target.ReceivedFrame >= ClientBossVisualAttackMaxActiveFrames)
                    return false;

                double age = now - draw.BossLoopFrame;
                if (age < ClientNetworkAttackMinActiveFrames - RenewalLeadFrames) return true;
                if ((draw.BossAdmission != null && LobbySession.NetRef?.GuestAdmission == null) ||
                    !clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var applied) ||
                    !ShouldProcessClientVisualState(mob))
                    return age < ClientNetworkAttackMinActiveFrames;
                // A fresh transition can arrive after a hitch or late in the motion
                // window. Give post-update its attempt before interrupting the skill.
                // Observe replaces the applied payload on success and removes it on
                // failure. Neither the attack clock nor the loop deadline moves here.
                if (!SameLoop(applied, target.AnimPayload))
                    return age < ClientNetworkAttackMinActiveFrames ||
                        (now - target.ReceivedFrame < ClientNetworkAttackMinActiveFrames &&
                         TryGetParsedAnimPayloadCached(target.AnimPayload, out _));
                if (age < limit - RenewalLeadFrames) return true;

                // Only extend the callback window. Restarting the attack clock would
                // give a newly queued skill another 600F and unlock the guest's AI.
                draw.BossLoopFrame = now;
                Loop.Add();
                return true;
            }
        }

        private enum BossAnimResult { Failed, Unchanged, Changed }

        private static BossAnimResult ApplyBossAnimPayloadForce(Mob mob, string payload)
        {
            if (mob == null || string.IsNullOrWhiteSpace(payload))
                return BossAnimResult.Failed;

            if (!TryGetParsedAnimPayloadCached(payload, out var parsed))
                return BossAnimResult.Failed;

            try
            {
                var spr = mob.spr;
                if (spr == null)
                    return BossAnimResult.Failed;

                var animManager = GetMobAnimManager(mob);
                var top = GetTopAnimInstance(animManager);

                var currentGroup = top?.group?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(currentGroup))
                    currentGroup = spr.groupName?.ToString() ?? string.Empty;

                // Randomized anim variants (walkIdleA / walkIdleB / ...) are rolled independently
                // per peer. They are the same logical state, so the client's locally chosen
                // variant must not be restarted (or, worse, swapped in place) every frame just
                // because the host rolled another letter.
                var groupsMatch = string.Equals(currentGroup, parsed.Group, StringComparison.Ordinal) ||
                                  IsSameAnimVariantFamily(currentGroup, parsed.Group);

                bool changed = false;
                if (!groupsMatch)
                {
                    if (BossClipEnded(mob, payload))
                        return BossAnimResult.Unchanged;

                    // CRASH FIX (bossanim-framesafe): never assign top.group / spr.groupName in place.
                    // Swapping the group string while the anim instance keeps its old frame index
                    // makes the next AnimManager._update fetch an out-of-range frame
                    // ("Unknown frame: behemothWalkIdleB(60)") and hard-crashes the render loop.
                    // Group changes must go through play(), which resets the frame counter, and
                    // only to groups this sprite's lib actually contains.
                    if (animManager == null || !SpriteHasAnimGroup(spr, parsed.Group))
                        return BossAnimResult.Failed;

                    if (!TryBeginForcedBossAnimGroup(mob, parsed.Group))
                        return BossAnimResult.Failed;

                    // No seek for a boss: a frame of a protected action can carry its callback.
                    var played = animManager.play(parsed.Group.AsHaxeString(), null, null);
                    if (ReadClientAnimCue(mob, payload).Loops)
                        played.loop(null);
                    changed = true;
                    top = GetPlayedAnimInstance(animManager);
                }

                if (top != null)
                {
                    RememberBossClip(mob, payload, top);
                    if (top.reverse != parsed.Reverse)
                    {
                        top.reverse = parsed.Reverse;
                        changed = true;
                    }
                    if (System.Math.Abs(top.speed - parsed.Speed) > ClientAnimSpeedEpsilon)
                    {
                        top.speed = parsed.Speed;
                        changed = true;
                    }
                }

                return changed ? BossAnimResult.Changed : BossAnimResult.Unchanged;
            }
            catch
            {
                return BossAnimResult.Failed;
            }
        }

        /// <summary>
        /// True when the sprite's currently attached lib actually contains <paramref name="group"/>.
        /// Boss transformations swap sprite libs natively; a host anim name from the other side of
        /// such a swap must be ignored instead of handed to slib (which throws).
        /// </summary>
        private static bool SpriteHasAnimGroup(HSprite? spr, string group)
        {
            if (spr == null || string.IsNullOrWhiteSpace(group))
                return false;

            try
            {
                var groups = spr.lib?.groups;
                return groups != null && groups.exists(group.AsHaxeString());
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSameAnimVariantFamily(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;

            return StripAnimVariantSuffix(a).SequenceEqual(StripAnimVariantSuffix(b));
        }

        private static ReadOnlySpan<char> StripAnimVariantSuffix(string group)
        {
            // Dead Cells names randomized variants with a single trailing capital letter after a
            // lowercase/digit character (behemothWalkIdleA, behemothWalkIdleB, ...).
            if (group.Length >= 2)
            {
                var last = group[^1];
                if (last >= 'A' && last <= 'Z')
                {
                    var prev = group[^2];
                    if ((prev >= 'a' && prev <= 'z') || (prev >= '0' && prev <= '9'))
                        return group.AsSpan(0, group.Length - 1);
                }
            }

            return group;
        }

        /// <summary>
        /// Rate-limits forced boss anim group restarts. If native client code re-picks a different
        /// group right after a forced play(), re-forcing the same target every frame would pin the
        /// boss to frame 0 forever. One forced restart per target group per short window keeps the
        /// visual converging without fighting the local animation state machine at frame rate.
        /// </summary>
        private static bool TryBeginForcedBossAnimGroup(Mob mob, string group)
        {
            double frame = 0.0;
            try
            {
                var level = mob._level ?? currentLevel;
                if (level != null)
                    frame = level.ftime;
            }
            catch
            {
            }

            lock (Sync)
            {
                if (clientLastForcedBossAnimByMob.TryGetValue(mob, out var last) &&
                    string.Equals(last.Group, group, StringComparison.Ordinal))
                {
                    var delta = frame - last.Frame;
                    if (delta >= 0.0 && delta < ClientBossAnimForceReplayCooldownFrames)
                        return false;
                }

                clientLastForcedBossAnimByMob[mob] = (group, frame, null, null);
                return true;
            }
        }

        // The clip that shows this payload, played here or found on the sprite.
        private static void RememberBossClip(Mob mob, string payload, AnimInstance clip)
        {
            lock (Sync)
            {
                clientLastForcedBossAnimByMob.TryGetValue(mob, out var last);
                clientLastForcedBossAnimByMob[mob] = last with { Payload = payload, Clip = clip };
            }
        }

        // A one-shot leaves the stack on its own, and the boss falls back to a local clip until the host moves on. That
        // is no drift to repair: another play() would show the action twice. AnimManager._update counts the plays of a
        // clip down to zero only at its real end. A local play() in between leaves them alone.
        private static bool BossClipEnded(Mob mob, string payload)
        {
            AnimInstance? clip;
            lock (Sync)
            {
                if (!clientLastForcedBossAnimByMob.TryGetValue(mob, out var last) ||
                    !string.Equals(last.Payload, payload, StringComparison.Ordinal) ||
                    !clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var applied) ||
                    !string.Equals(applied, payload, StringComparison.Ordinal))
                    return false;
                clip = last.Clip;
            }
            return clip is { plays: <= 0 } && !ReadClientAnimCue(mob, payload).Loops;
        }

        private static long s_livingTrackedBossCacheTickMs;
        private static bool s_livingTrackedBossCacheValue;

        /// <summary>
        /// True while any tracked, non-destroyed boss encounter combatant is still alive in the
        /// current level. Unlike a level-id check this goes false the moment the fight is actually
        /// over, and it covers Boss Rush duo clones that can outlive the primary Level.boss.
        /// Cached for 250ms — callers poll it per frame from door/interaction code.
        /// </summary>
        internal static bool HasLivingTrackedBoss()
        {
            var now = System.Environment.TickCount64;
            if (s_livingTrackedBossCacheTickMs != 0 && now - s_livingTrackedBossCacheTickMs < 250)
                return s_livingTrackedBossCacheValue;

            var alive = false;
            lock (Sync)
            {
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var mob = trackedMobs[i];
                    if (mob == null)
                        continue;
                    try
                    {
                        if (mob.destroyed || mob.life <= 0)
                            continue;
                        if (Bosses.BossSyncHelpers.IsBossMob(mob))
                        {
                            alive = true;
                            break;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            s_livingTrackedBossCacheValue = alive;
            s_livingTrackedBossCacheTickMs = now;
            return alive;
        }
    }
}
