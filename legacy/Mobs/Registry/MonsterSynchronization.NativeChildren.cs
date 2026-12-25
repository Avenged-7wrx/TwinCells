// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using dc.en;
using dc.en.mob;
using dc.tool.skill;
using Spawn = NetNode.MobSpawn;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #2358 removes level indexes, not the arrays private to an enemy. In
    // particular #20140 runs AFTER Mob.onDie, and silent retirement skips it.
    private static class NativeChildren
    {
        private sealed class Birth
        {
            internal Spawn Place;
            internal int Parent;
            internal long First;
        }

        // IDs only. A replacement or a new HashLink wrapper must resolve through
        // both indexes again. Same-cell flag 32 identifies a wave, never a body.
        private static readonly Dictionary<int, Birth> Flies = new();
        private static readonly Dictionary<int, ((int X, int Y) Cell, long At)> Cues = new();
        private static bool changed;

        internal static void Reset()
        {
            Flies.Clear();
            Cues.Clear();
            changed = false;
        }

        internal static void Published(int id, string type, Spawn place)
        {
            if ((!place.Known && place.Flags != 32) || !type.AsSpan(type.LastIndexOf('|') + 1).SequenceEqual(nameof(S_ZombieFly))) return;
            if (!Flies.TryGetValue(id, out var birth) && Flies.Count < BirthCapacity) Flies[id] = birth = new();
            if (birth != null && birth.Place.Flags == 0) { birth.Place = place; changed = true; }
        }

        internal static void Bound(Mob mob, int id)
        {
            if (mob is S_ZombieFly)
            {
                if (Flies.Count < BirthCapacity && !Flies.ContainsKey(id)) Flies.Add(id, new());
                changed = true;
            }
            if (mob is FlyZombie) changed = true;
        }

        private static (int X, int Y) Cell(double x, double y) =>
            ((int)Math.Floor(x / PixelsPerCase), (int)Math.Ceiling(y / PixelsPerCase) - 1);

        internal static void Cue(NetNode.MobAttack attack)
        {
            if (attack.SkillId != OldSkillChargeCompletePacketPrefix + "birdCage") return;
            Cues[attack.Index] = (Cell(attack.X, attack.Y), Environment.TickCount64);
            changed = true;
        }

        // Keep #1505's attack animation, FX, reset and cooldown and #4962's
        // surrounding area. Only #27999 is the host's factory, including when
        // #4976 finishes a locally queued charge before the network completion.
        internal static void Execute(dc.tool.skill.Hook_OldSkill.orig_execute orig, OldSkill skill, double? ratio)
        {
            var execute = skill.dynOnExecute;
            try
            {
                skill.dynOnExecute = static _ => { };
                orig(skill, ratio);
            }
            finally { skill.dynOnExecute = execute; }
        }

        // #20190 pairs two existing Fugitives. Preserve a new partner selected by
        // native init. The old one may be parked and admitted again before GC.
        internal static void Resume(Mob mob)
        {
            if (mob is Fugitive f && f.friend is { destroyed: false, life: > 0, friend: null } other)
                other.friend = f;
        }

        internal static void Replaced(Mob old, Mob next)
        {
            if (SameActor(old, next)) return;
            if (old is Fugitive f && f.friend is { } friend && SameActor(f, friend.friend) &&
                next is Fugitive { friend: null } replacement)
            {
                friend.friend = replacement;
                replacement.friend = friend;
                f.friend = null!;
            }
            if (old is S_ZombieFly or FlyZombie) Leaving(old);
        }

        internal static void Leaving(Mob mob, bool hold = false)
        {
            switch (mob)
            {
                case S_ZombieFly fly:
                    // A local refill may have occupied the last slot when the
                    // admitted replacement arrived. Retry even after #20140.
                    changed = true;
                    // #858:1 precedes destroy. Leave the real death's callback
                    // alone. A held body has not yet been marked onDieDone.
                    if (!fly.onDieDone) Detach(fly);
                    break;
                case FlyZombie zombie when !zombie.onDieDone && zombie.children is { } children:
                    // #20144:518 can kill the parent synchronously inside a
                    // shield hit. That walk still reads linked and parent at
                    // 346 and 541. Only a silent retirement owns these links.
                    while (children.length > 0)
                    {
                        object child = children.getDyn(children.length - 1);
                        if (!children.remove(child)) break;
                        if (child is S_ZombieFly f && SameActor(zombie, f.parent))
                        {
                            f.parent = null!;
                            f.linked = null!;
                        }
                    }
                    break;
                case Fugitive fugitive when fugitive.friend is { } friend && SameActor(fugitive, friend.friend):
                    // #20201 reads the friend's cell even after a silent discard.
                    if (!fugitive.onDieDone)
                    {
                        friend.friend = null!;
                        if (!hold) fugitive.friend = null!;
                    }
                    break;
            }
        }

        private static void Detach(S_ZombieFly fly)
        {
            fly.linked = null!;
            if (fly.parent is not FlyZombie zombie) return;
            fly.parent = null!;
            if (zombie.children?.remove(fly) != true) return;
            if (zombie.destroyed || zombie.life <= 0 || !zombie.initDone) return;
            if (zombie.oldSkills is { length: > 0 }) zombie.resetBirdCageCooldown();
            Arrange(zombie);
        }

        private static void Arrange(FlyZombie zombie)
        {
            // #20129 reads entry zero unconditionally, then every positive
            // sibling except the second of a pair. Prune before calling native.
            var list = zombie.children;
            for (int i = list.length - 1; i >= 0; --i)
            {
                object item = list.getDyn(i);
                if (item is S_ZombieFly { destroyed: false, cd: not null } f && SameActor(zombie, f.parent)) continue;
                list.remove(item);
            }
            if (list.length != 0) zombie.reorganizeFlies();
        }

        private static bool Live(int id, Mob mob) => currentLevel is { } level &&
            IsLiveReplicaOwner(mob, level) && mob.cd != null && !BirthIsDead(id) &&
            MobToId.TryGetValue(mob, out int reverse) && id == reverse;

        private static (double X, double Y) Position(Mob mob) =>
            clientMobTargets.TryGetValue(mob, out var t) ? (t.X, t.Y) : (GetWorldX(mob), GetWorldY(mob));

        // A cold join has no historical attack. #20143:423..456 centres a
        // ring on (parent.x, parent.y - hei/2), #20129 spaces it evenly.
        // Require a coherent ring, never a nearest zombie or a lone outlier.
        private static bool Ring(int ownerId, FlyZombie owner, S_ZombieFly candidate)
        {
            if (owner.birdCageSkillInfo is not { } skill || skill.props?.count is not int max) return false;
            double radius = skill.radius * PixelsPerCase;
            var (cx, cy) = Position(owner);
            cy -= owner.hei * .5;
            double sx = 0, sy = 0;
            int n = 0;
            bool included = false;
            foreach (var (id, birth) in Flies)
            {
                // #27999 refills at today's cell. Older members of the same
                // ring retain their own origin. Exclude other cages and strays.
                if (birth.Parent != 0 && birth.Parent != ownerId ||
                    !IdToMob.TryGetValue(id, out var other) || other is not S_ZombieFly member ||
                    !Live(id, other) || member.parent is { } parent && !SameActor(owner, parent)) continue;
                var (x, y) = Position(other);
                double dx = x - cx, dy = y - cy;
                if (Math.Abs(Math.Sqrt(dx * dx + dy * dy) - radius) > PixelsPerCase) continue;
                if (++n > max) return false;
                if (SameActor(member, candidate)) included = true;
                sx += dx;
                sy += dy;
            }
            return included && n >= 3 && sx * sx + sy * sy <= n * n * PixelsPerCase * PixelsPerCase;
        }

        private static FlyZombie? Parent(Birth birth, S_ZombieFly fly, long now)
        {
            if (birth.Parent != 0)
                return IdToMob.TryGetValue(birth.Parent, out var prior) && prior is FlyZombie z && Live(birth.Parent, z) ? z : null;
            if (fly.parent is FlyZombie original && TryClientPointerOwner(original, out int known) &&
                IdToMob[known] is FlyZombie native && Live(known, native))
            {
                birth.Parent = known;
                return native;
            }
            if (birth.Place.Flags == 0) return null;
            if (birth.First == 0) birth.First = now;
            if (now - birth.First > 750) return null; // a later wave cannot claim an orphan
            // #27999:18..24 uses the parent's cell, not a random point on
            // the orbit. An admitted completion has the actual host position.
            // A join can have no cue. Never pick the nearest of two owners.
            int match = 0;
            bool explicitCue = false;
            var cell = (birth.Place.X, birth.Place.Y);
            var (fx, fy) = Position(fly);
            bool justBorn = Cell(fx, fy) == cell;
            foreach (var (id, actor) in IdToMob)
            {
                if (actor is not FlyZombie owner || !Live(id, owner)) continue;
                bool cue = Cues.TryGetValue(id, out var at) && now - at.At <= 750 && cell == at.Cell;
                if (!cue)
                {
                    if (explicitCue) continue;
                    var (x, y) = Position(owner);
                    if (!(justBorn && cell == Cell(x, y)))
                    {
                        if (owner.birdCageSkillInfo is not { } skill ||
                            Math.Abs(fx - x) > (skill.radius + 1) * PixelsPerCase || !Ring(id, owner, fly)) continue;
                    }
                }
                if (cue && !explicitCue) { match = 0; explicitCue = true; }
                match = match == 0 ? id : -1;
            }
            if (match <= 0) return null;
            birth.Parent = match;
            return (FlyZombie)IdToMob[match];
        }

        internal static void Settle()
        {
            if (!changed) return;
            lock (Sync)
            {
                changed = false;
                long now = Environment.TickCount64;
                HashSet<FlyZombie>? waves = null;
                foreach (var (id, birth) in Flies)
                {
                    if (!IdToMob.TryGetValue(id, out var actor) || actor is not S_ZombieFly fly || !Live(id, fly) ||
                        Parent(birth, fly, now) is not { } z || z.children is not { } list || z.birdCageSkillInfo is not { } info ||
                        info.props?.count is not int count || info.props.speed is not double speed) continue;

                    int slot = list.length;
                    bool present = false;
                    for (int i = 0; i < list.length; i++)
                    {
                        if (list.getDyn(i) is not S_ZombieFly other) continue;
                        if (SameActor(fly, other)) { present = true; break; }
                        if (slot == list.length && TryClientPointerOwner(other, out var prior) && prior > id) slot = i;
                    }
                    if (present || list.length >= count) continue;
                    if (fly.parent != null) Detach(fly);
                    fly.parent = z;
                    fly.distance = info.radius * PixelsPerCase;
                    fly.angSpeedFctr = speed;
                    if (slot == list.length) list.push(fly);
                    else list.insert(slot, fly);
                    (waves ??= new()).Add(z);
                }
                if (waves != null) foreach (var zombie in waves) Arrange(zombie);
                if (Cues.Count > BirthCapacity) Cues.Clear();
            }
        }
    }
}
