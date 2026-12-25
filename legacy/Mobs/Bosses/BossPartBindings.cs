using System;
using System.Collections.Generic;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.pr;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly Dictionary<NetNode.MobSpawn, ClientBirth> s_finishedRuntimeBirths = new();
    private static readonly List<Mob> s_encounterRegistrations = new();

    // Planned level mobs may carry native-only drops (the shrine guardian). Runtime
    // spawns have no promised counterpart: their bound replica owns native completion.
    private static bool WaitForPlannedNativeDeathLocked(int id) =>
        s_birthById.TryGetValue(id, out var birth) && (birth.Spawn.Flags & NetNode.MobSpawn.Planned) != 0 &&
        !IsPlanUsedLocked(birth.Spawn) && DeferProvisionalDeathLocked(id);

    private static ClientBirth? RuntimeDeathOwner(Mob mob)
    {
        if (MobToId.TryGetValue(mob, out int id) && s_birthById.TryGetValue(id, out var birth) &&
            birth.Replica != null && SameActor(mob, birth.Replica) && !birth.Ambiguous &&
            birth.Spawn.Known && (birth.Spawn.Flags & NetNode.MobSpawn.Planned) == 0) return birth;
        return null;
    }

    private static void CompleteRuntimeDeath(ClientBirth? birth, Mob mob)
    {
        if (birth != null && NativeDeathCompleted(mob))
        {
            s_finishedRuntimeBirths[birth.Spawn] = birth;
        }
    }

    private static bool RetireFinishedCounterpart(Mob native)
    {
        if (s_finishedRuntimeBirths.Count == 0 || !s_origins.TryGetValue(native.HashlinkPointer, out var origin) ||
            !s_finishedRuntimeBirths.TryGetValue(origin.Spawn, out var birth) || !IsBirthCandidate(birth, native))
            return false;
        // The fallback already executed the terminal callback. An ordinary runtime cell
        // can also belong to a later factory turn, so keep that native recoverable.
        if (native is dc.en.mob.Boss) RetireCompletedNative(birth.Id, native);
        else HoldCompletedRuntime(native);
        if (OwnsPublishedBirth(birth.Id, native)) RemoveTrackedMobLocked(native, "completed_runtime_birth");
        birth.History?.Adopt(null);
        return true;
    }

    private static void FinishEncounterRegistrations()
    {
        if (s_encounterRegistrations.Count == 0) return;
        lock (Sync)
        {
            if (s_registeredNatives.Count != 0) FinalizeRegistrationsLocked();
            int count = s_encounterRegistrations.Count;
            for (int i = 0; i < count; i++)
            {
                var native = s_encounterRegistrations[i];
                if (!native.destroyed) RetireFinishedCounterpart(native);
            }
            s_encounterRegistrations.RemoveRange(0, count);
        }
    }

    internal static bool IsEncounterPart(string? type)
    {
        var signature = type.AsSpan();
        var kind = signature[(signature.LastIndexOf('|') + 1)..].Trim();
        return kind is nameof(BeholderTtcl) or nameof(HandBase) or nameof(Hand) or nameof(SecondaryHand) or nameof(Eye) or
            nameof(AmazonBrutal) or nameof(AmazonSurvival) or nameof(AmazonTactic) or nameof(Dooku) or nameof(DookuBeast);
    }

    private static bool IsOwnedPart(string kind) => IsEncounterPart(kind);

    private static Entity? PartOwner(Mob mob) => mob switch
    {
        BeholderTtcl t => t.bldr, HandBase h => h.giant, Eye e => e.giant,
        AmazonBase a => a.manager, Dooku d => d.manager, DookuBeast b => b.manager,
        _ => null
    };

    // Entries are immutable host births. The only lookup shared by peers is the owner:
    // a mob NetId, the Lighthouse's manager by his class, or Dracula's manager by his cells.
    internal static class BossPartRoster
    {
        private sealed class Publication(NetNode session, NetNode.MobRegistryEntry row)
        {
            internal readonly NetNode Session = session;
            internal NetNode.MobRegistryEntry Row = row;
            internal Mob? Actor;
            internal bool WaitingForTerminal;
            internal bool NativeVisible;
            internal bool SceneOwned;
        }
        private readonly record struct Visibility(int Uid, Mob Actor, bool Visible, bool OnScreen, bool OutOfGame, HSprite? Sprite, bool SpriteVisible)
        {
            public bool ReturnedToScene { get; init; }
        }
        private static readonly Dictionary<int, Publication> Live = new();
        private static readonly Dictionary<(long Owner, string Kind, int Side), int> Slots = new();
        private static readonly Dictionary<IntPtr, Visibility> Held = new();
        private static Beholder? requestedWave;
        private static NetNode.BossPartActivation? waveActivation;
        private static Mob? initializingPart;
        private static bool ownerChanged;
        internal static bool IsPart(Mob m) => m is BeholderTtcl or HandBase or Eye or AmazonBase or Dooku or DookuBeast;

        internal static bool Valid(string type, long owner, int mode, double hurt)
        {
            var kind = type.AsSpan();
            kind = kind[(kind.LastIndexOf('|') + 1)..].Trim();
            return kind switch
            {
                nameof(BeholderTtcl) => owner is > 0 and <= int.MaxValue && mode is 0 or 1 && double.IsFinite(hurt) && hurt >= 0,
                nameof(Hand) or nameof(SecondaryHand) or nameof(HandBase) => owner is > 0 and <= int.MaxValue && mode is 1 or 2 && hurt == 0,
                nameof(Eye) => owner is > 0 and <= int.MaxValue && mode == 0 && hurt == 0,
                nameof(AmazonBrutal) or nameof(AmazonSurvival) or nameof(AmazonTactic) or nameof(Dooku) or nameof(DookuBeast) =>
                    owner < 0 && mode == 0 && hurt == 0,
                _ => false
            };
        }

        // A Lighthouse has one AmazonManager: only #2394:718 makes one, for the marker that each of the three start rooms holds once.
        // He falls with collisions disabled, and he is the source of the chase fire: a hero with a force field (affect 28) pushes the source
        // of a hit aside, on each seat by another amount. So neither coordinate names him. The class does.
        // DookuManager disables physics (#9364), so both of its authored coordinates are stable.
        private static long Marker(Entity manager) =>
            manager is AmazonManager ? -1 : ~(((long)manager.cx << 32) | (uint)manager.cy);

        internal static long ServantMarker(AmazonBase sister) => sister.manager is { } manager ? Marker(manager) : 0;

        internal static string? ServantKind(string type)
        {
            var name = type.AsSpan();
            return name[(name.LastIndexOf('|') + 1)..].Trim() switch
            {
                nameof(AmazonBrutal) => nameof(AmazonBrutal),
                nameof(AmazonSurvival) => nameof(AmazonSurvival),
                nameof(AmazonTactic) => nameof(AmazonTactic),
                _ => null
            };
        }

        internal static string? ManagedSlotKind(string type)
        {
            var name = type.AsSpan();
            return name[(name.LastIndexOf('|') + 1)..].Trim() switch
            {
                nameof(Dooku) => nameof(Dooku),
                nameof(DookuBeast) => nameof(DookuBeast),
                nameof(AmazonBrutal) => nameof(AmazonBrutal),
                nameof(AmazonSurvival) => nameof(AmazonSurvival),
                nameof(AmazonTactic) => nameof(AmazonTactic),
                _ => null
            };
        }

        private static int AttackTier(Mob mob) =>
            (int)(((long)mob.brutalityTier + mob.tacticTier + mob.survivalTier) / 3);

        internal static NetNode.MobRegistryEntry Describe(NetNode.MobRegistryEntry row, Mob part)
        {
            var owner = PartOwner(part);
            if (owner == null || !part.initDone) return row;
            long parent = owner is Mob body ? MobToId.GetValueOrDefault(body) : Marker(owner);
            return row with { BossOwner = parent, BossSlot = part is HandBase hand ? (hand.right ? 2 : 1) :
                part is BeholderTtcl { sweepEnable: true } ? 1 : 0, HurtParent = part is BeholderTtcl t ? t.hurtParent : 0,
                Activation = new(System.Math.Max(1, AttackTier(part)), System.Math.Max(1, part.trueLifeTier), part.visible) };
        }

        private static Entity? Owner(NetNode.MobRegistryEntry row)
        {
            var level = currentLevel;
            if (level == null) return null;
            if (row.BossOwner > 0)
            {
                if (!IdToMob.TryGetValue((int)row.BossOwner, out var mob) || !IsLiveReplicaOwner(mob, level) ||
                    !MobToId.TryGetValue(mob, out var id) || id != row.BossOwner) return null;
                return ExtractRuntimeClassKey(row.Type) == nameof(BeholderTtcl) ? mob is Beholder { isDying: false } ? mob : null : mob is Giant ? mob : null;
            }
            int classId = ServantKind(row.Type) != null ? AmazonIndex : DookuIndex;
            if (level.entitiesByClass?.get(classId) is not ArrayObj candidates) return null;
            Entity? result = null;
            for (int i = 0, count = candidates.length; i < count; i++)
            {
                if (candidates.getDyn(i) is not Entity manager || Marker(manager) != row.BossOwner || !IsLiveReplicaOwner(manager, level)) continue;
                if (result != null) return null;
                result = manager;
            }
            return result;
        }

        internal static bool HasPublication(int id) => Live.ContainsKey(id);

        internal static bool Receive(NetNode net, NetNode.MobRegistryEntry row)
        {
            if (!IsEncounterPart(row.Type)) return false;
            if (BirthIsDead(row.NetId) || row.Activation is { Valid: false } || !Valid(row.Type, row.BossOwner, row.BossSlot, row.HurtParent)) return true;
            if (!Live.TryGetValue(row.NetId, out var publication))
            {
                string kind = ServantKind(row.Type) ?? ExtractRuntimeClassKey(row.Type);
                if (kind != nameof(BeholderTtcl))
                {
                    if (!ClaimSlot(row, kind)) return true;
                }
                Live.Add(row.NetId, publication = new(net, row));
            }
            else if (publication.Row.BossOwner != row.BossOwner || publication.Row.Type != row.Type ||
                (ExtractRuntimeClassKey(row.Type) != nameof(BeholderTtcl) && publication.Row.BossSlot != row.BossSlot)) return true;
            if (publication.Actor is BeholderTtcl live && !live.destroyed && !live.onDieDone)
            {
                if (row.BossSlot == 1 && !live.sweepEnable) live.enableSweep();
                live.hurtParent = row.HurtParent;
            }
            publication.Row = row;
            if (!Materialize(publication, refresh: true) && !s_deferredOwnedReplicas.ContainsKey(row.NetId))
                TryDeferOwnedReplicaLocked(net, row, durable: true);
            return true;
        }

        internal static Mob? Find(int id) => Live.TryGetValue(id, out var p) ? p.Actor : null;

        private static bool ClaimSlot(NetNode.MobRegistryEntry row, string kind)
        {
            var slot = (row.BossOwner, kind, row.BossSlot);
            if (Slots.TryGetValue(slot, out var previous) && previous != row.NetId)
            {
                if (previous > row.NetId) return false;
                if (Live.Remove(previous, out var old)) Retire(old);
                Withdraw(previous);
            }
            Slots[slot] = row.NetId;
            return true;
        }

        // A reconnect has no preceding live row. Only the newest birth in this authored
        // slot may complete its native actor. Never construct a sister to replay history.
        internal static Mob? BindServantDeath(NetNode net, NetNode.MobRegistryEntry row, string kind)
        {
            if (!ClaimSlot(row, kind)) { Withdraw(row.NetId); return null; }
            if (!Live.TryGetValue(row.NetId, out var p)) Live.Add(row.NetId, p = new(net, row));
            if (p.Row.BossOwner != row.BossOwner || p.Row.Type != row.Type) return null;
            p.WaitingForTerminal = true;
            if (s_clientMobLifecycle.IsDead(row.Generation, row.NetId))
            {
                if (RetireCompletedServant(p, kind)) { p.WaitingForTerminal = false; return null; }
            }
            else if (Materialize(p))
            {
                AcceptClientDeathLocked(row.NetId);
                p.WaitingForTerminal = false;
                return p.Actor; // The manifest dispatches the native callback outside the tracking lock.
            }
            AcceptClientDeathLocked(row.NetId);
            if (!s_deferredOwnedReplicas.ContainsKey(row.NetId))
                TryDeferOwnedReplicaLocked(net, row, durable: true);
            return null;
        }

        internal static bool TryMaterialize(int id, out Mob? actor)
        {
            actor = null;
            if (BirthIsDead(id) || !Live.TryGetValue(id, out var p) || !Materialize(p)) return false;
            actor = p.Actor;
            return true;
        }

        private static void Retire(Publication p)
        {
            if (p.Actor is not { } old) return;
            p.Actor = null;
            if (MobToId.TryGetValue(old, out int id) && id == p.Row.NetId)
                RemoveTrackedMobLocked(old, "boss_part_owner_changed");
            if (!old.destroyed) DiscardFailedOwnedReplica(old);
        }

        // The live row arrived before the Giant existed. A subsequent death belongs
        // to that host ID only. Give it a dedicated, hidden callback recipient so it
        // cannot consume a replacement owner's hands/eye, even before their rows arrive.
        internal static bool HoldUnboundTerminal(int id, string type)
        {
            // A bare MOBDIE carries no manager marker. AcceptClientDeathLocked already
            // fences stale live packets. Leave native completion pending for the manifest.
            if (!Live.TryGetValue(id, out var p)) return ManagedSlotKind(type) != null;
            if (p.Actor != null || !(IsNativeGiantPart(ExtractRuntimeClassKey(p.Row.Type)) || ManagedSlotKind(p.Row.Type) != null) ||
                !s_deferredOwnedReplicas.ContainsKey(id)) return false;
            p.WaitingForTerminal = true;
            return true;
        }

        internal static bool StillWaitingForTerminal(int id)
        {
            if (!Live.TryGetValue(id, out var p) || !p.WaitingForTerminal) return false;
            if (s_clientMobLifecycle.IsDead(p.Row.Generation, id) && ManagedSlotKind(p.Row.Type) is { } kind)
            {
                p.WaitingForTerminal = !RetireCompletedServant(p, kind);
                return p.WaitingForTerminal;
            }
            if (!Materialize(p)) return true;
            p.WaitingForTerminal = false;
            RunAuthoritativeClientDeathNow(p.Actor!);
            return false;
        }

        private static AmazonBase? ServantInSlot(AmazonManager manager, string kind) => kind switch
        {
            nameof(AmazonBrutal) => manager.amazonBrutal,
            nameof(AmazonSurvival) => manager.amazonSurvival,
            nameof(AmazonTactic) => manager.amazonTactic,
            _ => null
        };

        private static Mob? ManagedOriginal(Entity manager, string kind)
        {
            var actor = manager switch
            {
                AmazonManager sisters => ServantInSlot(sisters, kind),
                DookuManager dracula when kind == nameof(DookuBeast) => dracula.dookuBeast ?? dracula._level.boss as DookuBeast,
                DookuManager dracula when kind == nameof(Dooku) => dracula._level.boss as Dooku,
                _ => (Mob?)null
            };
            return actor != null && SameActor(manager, PartOwner(actor)) && OnReplicaLevel(actor, manager._level) ? actor : null;
        }

        // The original death already ran for this birth. A reconstructed manager
        // needs its own slot retired, without repeating loot, scenes or onDie.
        private static bool RetireCompletedServant(Publication p, string kind)
        {
            if (!ReferenceEquals(p.Session, LobbySession.NetRef) || p.Row.Generation != s_levelIdentityToken ||
                Owner(p.Row) is not { } manager || ManagedOriginal(manager, kind) is not { } native ||
                !native.initDone ||
                ClientPointerOwnedByOther(native, p.Row.NetId)) return false;
            RetireCompletedNative(p.Row.NetId, native);
            return true;
        }

        private static bool Materialize(Publication p, bool refresh = false)
        {
            var row = p.Row;
            if (!ReferenceEquals(p.Session, LobbySession.NetRef) || row.Generation != s_levelIdentityToken) return false;
            if (p.Actor == null && !CanBuildReplica(row.NetId)) return false;
            var owner = Owner(row);
            if (p.Actor is { } old)
            {
                if (!old.destroyed && !old.onDieDone && owner != null && SameActor(owner, PartOwner(old)) &&
                    OwnsPublishedBirth(row.NetId, old) && !(owner is Giant g && ConstructorSlotChanged(g, old)))
                {
                    if (refresh && !p.WaitingForTerminal && row.Activation is { } updated) ApplyPublishedState(old, updated);
                    return true;
                }
                Retire(p);
            }
            if (owner == null) return false;
            Mob? actor;
            try
            {
                actor = owner switch
                {
                    Beholder body => SpawnTentacle(body, row),
                    Giant giant => GiantSlot(giant, ExtractRuntimeClassKey(row.Type), row.BossSlot == 2, p.WaitingForTerminal, row.Activation),
                    _ => SpawnManaged(owner, p)
                };
            }
            catch (Exception ex)
            {
                ReplicaFailed(row.NetId);
                MobSyncTrace.LogClientSpawn(row.Type, false, ex.GetType().Name);
                return false;
            }
            if (actor == null)
            {
                // A missing scene slot or a late manager is a wait, not a failed constructor.
                if (owner is Beholder) ReplicaFailed(row.NetId);
                return false;
            }
            p.Actor = actor;
            BindSpawnedRegistryMobLocked(row, actor);
            if (s_birthById.TryGetValue(row.NetId, out var birth))
            {
                birth.BoundNative = actor;
                birth.Replica = null;
                if (birth.Life >= 0) { actor.maxLife = birth.MaxLife; actor.life = birth.Life; }
            }
            s_clientMobTombstonesBySyncId.Remove(row.NetId);
            if (p.WaitingForTerminal)
            {
                if (actor is not AmazonBase) Hold(actor);
            }
            else
            {
                RestoreHeld(actor);
                p.NativeVisible = actor.visible;
                if (row.Activation is { } state) ApplyPublishedState(actor, state);
            }
            return true;
        }

        // Camera culling is local. The host publishes the entity's visibility and the
        // effective tiers used by the native attack source, independently of scaled HP.
        private static void ApplyPublishedState(Mob actor, NetNode.BossPartActivation state)
        {
            if (actor.visible != state.Visible || (actor is AmazonSurvival && !state.Visible))
                SetPartVisible(actor, state.Visible);
            if (AttackTier(actor) != state.AttackTier)
                actor.brutalityTier = actor.survivalTier = actor.tacticTier = state.AttackTier;
            if (actor.trueLifeTier != state.LifeTier) actor.trueLifeTier = state.LifeTier;
        }

        private static void SetPartVisible(Mob actor, bool visible)
        {
            actor.visible = visible;
            bool inView = visible && !actor.isOutOfGame;
            if (actor.spr is { } sprite) sprite.set_visible(inView && sprite.alpha >= 0.03);
            if (actor is not AmazonSurvival sister) return;
            sister.chainHookLeft?.set_visible(inView);
            sister.chainHookRight?.set_visible(inView);
            SetChainBatches(sister, inView && sister.chainHookRight is { isBack: true });
        }

        private static void SetChainBatches(AmazonSurvival sister, bool visible)
        {
            sister.chainLeft?.chainSpriteBatch?.set_visible(visible);
            sister.chainRight?.chainSpriteBatch?.set_visible(visible);
        }

        // #1504 writes chargeF before calling into charge start. Even a
        // failed prepare can therefore leave a live native charge callback.
        internal static bool ReadyForSecondFight(AmazonBase sister, string? skill)
        {
            if (Live.Count == 0 || sister.destroyed || sister.life <= 0 ||
                !MobToId.TryGetValue(sister, out int key) || !Live.TryGetValue(key, out var owner) ||
                !SameActor(sister, owner.Actor) || !IsClient(LobbySession.NetRef)) return true;

            var tactic = sister as AmazonTactic;
            if (sister.inSecondBossFight)
            {
                // #7009 can find no spot. Do not overwrite any real destination.
                sister.lastStablePt ??= new dc.tool.CPoint(sister.cx, sister.cy);
                sister.teleportTo ??= new dc.tool.CPoint(sister.cx, sister.cy);
                if (sister is AmazonSurvival)
                    return skill != "teleportJump" || sister.aTarget is { destroyed: false }; // #7065:226/449
                if (tactic != null) tactic.currentSpot ??= new dc.tool.CPoint(sister.cx, sister.cy);
            }
            if (tactic == null) return true;
            // The guest gets that flag only at the end of HIS scene (#15905), and #15668 clears it for the
            // third fight. A host who walked in first has his Euterpe shoot before that, so the pair that
            // #27274 and #27275 read may not wait for it.
            if (skill == null && tactic.curTargetEntity == null && tactic.oldSkills is { } skills)
            {
                // A charge can cross the intro boundary before #15905.
                for (int i = 0; i < skills.length; i++)
                    if (skills.getDyn(i) is dc.tool.skill.OldSkill { chargeF: > 0 } active &&
                        active.id?.ToString() == "shoot") { skill = "shoot"; break; }
            }
            if (skill != "shoot") return true;
            // Replaying shoot bypasses #7264 -> #7260. #27274 returns on
            // null curTarget but #27275:6 still reads curTargetEntity.cx.
            var level = tactic._level;
            if (level?.game?.hero is not { destroyed: false } hero || !OnReplicaLevel(hero, level)) return false;
            if (tactic.curTargetEntity is not { destroyed: false } target || !OnReplicaLevel(target, level))
            {
                target = tactic.aTarget is { destroyed: false } aim && OnReplicaLevel(aim, level) ? aim : hero;
                tactic.curTargetEntity = target;
            }
            tactic.curTarget ??= new dc.tool.CPoint(target.cx, target.cy);
            return true;
        }

        internal static void FixedUpdateCalliope(Hook_AmazonSurvival.orig_fixedUpdate orig, AmazonSurvival sister)
        {
            ReadyForSecondFight(sister, null);
            orig(sister);
            // Native fixedUpdate sets both scroller batches visible on every retracted
            // tick. Native postUpdate may then show the segments inside those batches.
            if (Live.Count != 0 && MobToId.TryGetValue(sister, out int id) && Live.TryGetValue(id, out var p) &&
                p.Row.Activation is { Visible: false } && SameActor(sister, p.Actor))
            {
                if (sister.visible) SetPartVisible(sister, false);
                else SetChainBatches(sister, false);
            }
        }

        // The native routine walks the entire class bucket after constructing its actors.
        // Give it a one-record batch so enabling sweep never rebuilds another actor's skills.
        // registerEntity still appends to every other native level index in the usual way.
        private static BeholderTtcl? SpawnTentacle(Beholder body, NetNode.MobRegistryEntry row)
        {
            var index = body._level.entitiesByClass;
            const int key = TentacleIndex;
            var original = index.get(key) as ArrayObj;
            var batch = (ArrayObj)ArrayUtils.CreateDyn().array;
            var prior = requestedWave;
            var priorActivation = waveActivation;
            bool complete = false;
            using var build = new ReplicaBuild();
            try
            {
                index.set(key, batch);
                requestedWave = body;
                waveActivation = row.Activation;
                body.createTentacles(1, row.BossSlot == 1);
                if (batch.length != 1 || batch.getDyn(0) is not BeholderTtcl part ||
                    !IsInitializedReplica(part, body._level) || !SameActor(body, part.bldr)) return null;
                part.hurtParent = row.HurtParent;
                part.setPosPixel(row.X, FootY(row.Y));
                TryLockClientMobAiAuthority(part);
                original?.push(part);
                complete = true;
                return part;
            }
            finally
            {
                requestedWave = prior;
                waveActivation = priorActivation;
                if (original != null) index.set(key, original);
                if (!complete) DiscardFailedTentacles(batch);
            }
        }

        internal static void CreateTentacles(Hook_Beholder.orig_createTentacles orig, Beholder self, int count, bool sweep)
        {
            if (IsClient(LobbySession.NetRef) && MobSyncActive && LobbySession.NetRef?.LegacyMobRegistry != true &&
                (requestedWave != null || Live.Count != 0 || MobToId.ContainsKey(self)))
            {
                if (requestedWave == null || !SameActor(self, requestedWave)) return;
                requestedWave = null;
            }
            orig(self, count, sweep);
        }

        internal static void ConstructTentacle(Hook__BeholderTtcl.orig___constructor__ orig, BeholderTtcl part,
            Level level, int x, int y, int damage, int life) =>
            orig(part, level, x, y, waveActivation?.AttackTier ?? damage, waveActivation?.LifeTier ?? life);

        private static bool ConstructorSlotChanged(Giant giant, Mob active)
        {
            Mob? slot = active switch { Hand h => h.right ? giant.rightHand : giant.leftHand, Eye => giant.eye, _ => null };
            return slot != null && !SameActor(slot, active) && !slot.destroyed && SameActor(giant, PartOwner(slot));
        }

        private static Mob? GiantSlot(Giant giant, string kind, bool right, bool terminal, NetNode.BossPartActivation? state)
        {
            Mob? actor = kind switch { nameof(Eye) => giant.eye, nameof(Hand) => right ? giant.rightHand : giant.leftHand, _ => null };
            var hands = giant.hands;
            int replace = -1;
            if (hands != null && kind != nameof(Eye))
                for (int i = 0; i < hands.length; i++)
                    if (hands.getDyn(i) is HandBase h && h.GetType().Name == kind && h.right == right)
                    { replace = i; actor ??= h; if (!h.destroyed) { actor = h; break; } }
            if (!terminal && actor != null && IsLiveReplicaOwner(actor, giant._level) && SameActor(giant, PartOwner(actor))) return actor;
            // A constructor slot can have gone away during GC, a retained-level reconnect,
            // or a local unregister. Rebuild that exact side for this owner only.
            using var build = new ReplicaBuild();
            actor = null;
            try
            {
                int damage = state?.AttackTier ?? AttackTier(giant);
                int life = state?.LifeTier ?? giant.trueLifeTier;
                actor = kind switch
                {
                    nameof(Hand) => new Hand(giant, right, damage, life),
                    nameof(SecondaryHand) => new SecondaryHand(giant, right, damage, life),
                    nameof(Eye) => new Eye(giant, damage, life),
                    _ => null
                };
                if (actor == null) return null;
                actor.init();
                RequireReplicaInit(actor, giant._level);
                if (terminal) return actor;
                if (actor is Eye eye) giant.eye = eye;
                if (actor is Hand hand)
                {
                    if (right) giant.rightHand = hand; else giant.leftHand = hand;
                }
                if (actor is SecondaryHand secondary && giant.body != null) secondary.addToBody(giant.body);
                if (actor is HandBase && hands != null)
                {
                    if (replace < 0) hands.push(actor); else hands.setDyn(replace, actor);
                }
                TryLockClientMobAiAuthority(actor);
                return actor;
            }
            catch { if ((actor ?? s_registeredReplica) is { } failed) DiscardFailedOwnedReplica(failed); throw; }
        }

        private static Mob? SpawnManaged(Entity manager, Publication publication)
        {
            var row = publication.Row;
            bool terminal = publication.WaitingForTerminal;
            var level = manager._level;
            int x = (int)System.Math.Floor(row.X / PixelsPerCase), y = (int)System.Math.Floor(row.Y / PixelsPerCase);
            Mob? actor = null;
            bool constructed = false;
            bool sceneOwned = false;
            var prior = initializingPart;
            var kind = ServantKind(row.Type) ?? ExtractRuntimeClassKey(row.Type);
            // #7061/#7189/#7235 can publish a slot inside init, before the
            // position and init checks complete. Undo only this build's write.
            Mob? saved = manager is AmazonManager am ? ServantInSlot(am, kind) :
                manager is DookuManager dm ? dm.dookuBeast : null;
            using var build = new ReplicaBuild();
            try
            {
                if (manager is AmazonManager lighthouse && ServantInSlot(lighthouse, kind) is { } sister &&
                    IsLiveReplicaOwner(sister, level) && SameActor(manager, sister.manager) && !MobToId.ContainsKey(sister))
                {
                    // This initialized manager slot already owns its links, tiers and graphics.
                    RestoreHeld(sister);
                    if (!terminal)
                    {
                        sister.setPosPixel(row.X, FootY(row.Y));
                        TryLockClientMobAiAuthority(sister);
                    }
                    return sister;
                }
                if (manager is DookuManager && ManagedOriginal(manager, kind) is { } native && IsLiveReplicaOwner(native, level) &&
                    !ClientPointerOwnedByOther(native, row.NetId))
                {
                    actor = native;
                    sceneOwned = true;
                }
                if (actor == null)
                {
                    foreach (var shell in Held.Values)
                        if (shell.Actor.GetType().Name == kind && shell.Uid == shell.Actor.__uid && !shell.Actor.destroyed && !shell.Actor.onDieDone &&
                            (!terminal || (shell.Actor.initDone && SameActor(manager, PartOwner(shell.Actor)))) &&
                            OnReplicaLevel(shell.Actor, level) && SameActor(manager, PartOwner(shell.Actor) ?? NativeManager(level, manager is AmazonManager)))
                        {
                            actor ??= shell.Actor;
                            if (shell.ReturnedToScene)
                            {
                                actor = shell.Actor;
                                sceneOwned = true;
                                break;
                            }
                            if (manager is not DookuManager) break;
                        }
                }
                if (actor == null)
                {
                    if (terminal) return null;
                    if (!row.Activation.HasValue && level.map == null) return null;
                    int damage = row.Activation?.AttackTier ?? level.map.mobDmgTier;
                    int life = row.Activation?.LifeTier ?? level.map.mobLifeTier;
                    constructed = true;
                    actor = kind switch
                    {
                        nameof(AmazonBrutal) => new AmazonBrutal(level, x, y, damage, life, false),
                        nameof(AmazonTactic) => new AmazonTactic(level, x, y, damage, life, false),
                        nameof(AmazonSurvival) => new AmazonSurvival(level, x, y, damage, life, false),
                        nameof(Dooku) => new Dooku(level, x, y, damage, life),
                        nameof(DookuBeast) => new DookuBeast(level, x, y, damage, life),
                        _ => null
                    };
                }
                if (actor == null) return null;
                publication.SceneOwned = sceneOwned;
                // Native init can deliberately hide a form. Release the pre-init hold
                // before it runs, so its graphics and culling decisions survive admission.
                RestoreHeld(actor);
                LinkClientReplicaOwner(actor, manager);
                initializingPart = actor;
                if (!actor.initDone) actor.init();
                if (constructed) RequireReplicaInit(actor, level);
                if (manager is AmazonManager m)
                {
                    if (actor is AmazonBrutal b) m.amazonBrutal = b;
                    if (actor is AmazonSurvival s) m.amazonSurvival = s;
                    if (actor is AmazonTactic t) m.amazonTactic = t;
                }
                else if (actor is DookuBeast beast) ((DookuManager)manager).dookuBeast = beast;
                if (!terminal)
                {
                    actor.setPosPixel(row.X, FootY(row.Y));
                    TryLockClientMobAiAuthority(actor);
                }
                return actor;
            }
            catch
            {
                if (constructed && (actor ?? s_registeredReplica) is { } failed)
                {
                    if (manager is AmazonManager m && SameActor(failed, ServantInSlot(m, kind)))
                    {
                        if (failed is AmazonBrutal) m.amazonBrutal = saved as AmazonBrutal;
                        if (failed is AmazonTactic) m.amazonTactic = saved as AmazonTactic;
                        if (failed is AmazonSurvival) m.amazonSurvival = saved as AmazonSurvival;
                    }
                    if (manager is DookuManager d && SameActor(failed, d.dookuBeast)) d.dookuBeast = saved as DookuBeast;
                    DiscardFailedOwnedReplica(failed);
                }
                throw;
            }
            finally { initializingPart = prior; }
        }

        // These factories are retained by the level/scene. Native init looks up the
        // first manager in its class bucket when the constructor has no manager link.
        private static Entity? NativeManager(Level level, bool lighthouse) =>
            level.entitiesByClass?.get(lighthouse ? AmazonIndex : DookuIndex)
                is ArrayObj { length: > 0 } entries ? entries.getDyn(0) as Entity : null;

        internal static T? AdmittedFactoryPart<T>(Level level, bool lighthouse) where T : Mob
        {
            if (Live.Count == 0 || !IsClient(LobbySession.NetRef) || !MobSyncActive ||
                NativeManager(level, lighthouse) is not { } manager ||
                !Slots.TryGetValue((Marker(manager), typeof(T).Name, 0), out int id) || !Live.TryGetValue(id, out var p) ||
                p.Actor is not T actor || BirthIsDead(id) || !SameActor(manager, PartOwner(actor)) || !OwnsPublishedBirth(id, actor) ||
                !ReferenceEquals(p.Session, LobbySession.NetRef) || p.Row.Generation != s_levelIdentityToken ||
                !IsLiveReplicaOwner(actor, level) || !IsLiveReplicaOwner(manager, level)) return null;
            if (actor is Dooku or DookuBeast) p.SceneOwned = true;
            return actor;
        }

        internal static T PrepareFactoryReturn<T>(T actor) where T : Mob
        {
            if (!IsClient(LobbySession.NetRef) || !MobSyncActive || LobbySession.NetRef?.LegacyMobRegistry == true) return actor;
            if (!actor.initDone)
            {
                var prior = initializingPart;
                try
                {
                    RestoreHeld(actor);
                    initializingPart = actor;
                    actor.init();
                    Hold(actor);
                }
                finally { initializingPart = prior; }
            }
            // Only a factory return hands this reference to the cinematic. An
            // autonomous init can leave a second form of the same kind in Held.
            if (actor is Dooku or DookuBeast && Held.TryGetValue(actor.HashlinkPointer, out var held) && held.Uid == actor.__uid)
                Held[actor.HashlinkPointer] = held with { ReturnedToScene = true };
            return actor;
        }

        internal static Dooku CreateDooku(Hook__Dooku.orig_create orig, Level level, int x, int y, int damage, int life) =>
            AdmittedFactoryPart<Dooku>(level, false) ?? PrepareFactoryReturn(orig(level, x, y, damage, life));

        internal static DookuBeast CreateBeast(Hook__DookuBeast.orig_create orig, Level level, int x, int y, int damage, int life) =>
            AdmittedFactoryPart<DookuBeast>(level, false) ?? PrepareFactoryReturn(orig(level, x, y, damage, life));

        internal static AmazonSurvival CreateCalliope(Hook__AmazonSurvival.orig_create orig, Level level, int x, int y, int damage, int life, bool flee) =>
            AdmittedFactoryPart<AmazonSurvival>(level, true) ?? PrepareFactoryReturn(orig(level, x, y, damage, life, flee));

        // Mob.create constructs the three Servants and calls init directly. Their
        // scenes can retain these actors before MOBREG, so finish the native graphics
        // and manager registration before holding each actor for the host record.
        internal static void InitializeCalliope(Hook_AmazonSurvival.orig_init orig, AmazonSurvival actor)
        {
            orig(actor);
            HoldInitializedServant(actor);
        }

        internal static void InitializeBrutal(Hook_AmazonBrutal.orig_init orig, AmazonBrutal actor)
        {
            orig(actor);
            HoldInitializedServant(actor);
        }

        internal static void InitializeAmazonBase(Hook_AmazonBase.orig_init orig, AmazonBase actor)
        {
            orig(actor);
            // Euterpe inherits this method. The other sisters still have a concrete
            // init on the stack, which applies the hold when it finishes.
            if (actor is AmazonTactic) HoldInitializedServant(actor);
        }

        private static void HoldInitializedServant(AmazonBase actor)
        {
            if (IsClient(LobbySession.NetRef) && !SameActor(actor, initializingPart)) HoldUnlessBound(actor);
        }

        internal static bool AdmitInit(Mob actor)
        {
            if (!IsClient(LobbySession.NetRef) || SameActor(actor, initializingPart) || !MobSyncActive || LobbySession.NetRef?.LegacyMobRegistry == true) return true;
            Hold(actor);
            return false;
        }

        internal static void UseLegacyActors(NetNode net)
        {
            net.LegacyMobRegistry = true;
            foreach (var v in Held.Values)
                if (v.Uid == v.Actor.__uid && !v.Actor.destroyed) RestoreHeld(v.Actor);
            Held.Clear();
        }

        internal static void Hold(Mob actor)
        {
            if (!MobSyncActive || LobbySession.NetRef?.LegacyMobRegistry == true) return;
            var ptr = actor.HashlinkPointer;
            var sprite = actor.spr;
            if (!Held.TryGetValue(ptr, out var v) || v.Uid != actor.__uid)
                Held[ptr] = new(actor.__uid, actor, actor.visible, actor.isOnScreen, actor.isOutOfGame, sprite, sprite?.visible ?? false);
            // An initialized Servant may already be playing its scene. A shell
            // whose autonomous init was withheld still needs the ordinary hide.
            if (actor is AmazonBase { initDone: true }) return;
            actor.visible = actor.isOnScreen = false;
            actor.isOutOfGame = true;
            if (sprite is { visible: true }) sprite.set_visible(false);
        }

        private static void RestoreHeld(Mob actor)
        {
            if (!Held.Remove(actor.HashlinkPointer, out var v) || v.Uid != actor.__uid || actor is AmazonBase { initDone: true }) return;
            // The first-form intro writes both visibility flags on the returned actor
            // while we hold it. Keep that reveal when releasing our culling flags.
            bool revealed = v.ReturnedToScene && actor.visible;
            bool spriteRevealed = v.ReturnedToScene && actor.spr?.visible == true;
            actor.visible = revealed || v.Visible; actor.isOnScreen = v.OnScreen; actor.isOutOfGame = v.OutOfGame;
            if (v.Sprite != null && actor.spr is { } sprite && sprite.HashlinkPointer == v.Sprite.HashlinkPointer)
                sprite.set_visible(spriteRevealed || v.SpriteVisible);
        }

        internal static void RetireOwner(Entity owner)
        {
            foreach (var p in Live.Values)
                if (p.Actor != null && SameActor(owner, PartOwner(p.Actor)))
                {
                    Retire(p);
                    if (!BirthIsDead(p.Row.NetId) && LobbySession.NetRef is { } net)
                        TryDeferOwnedReplicaLocked(net, p.Row, durable: true);
                }
            OwnerChanged();
        }

        internal static void GiantReady(Giant giant)
        {
            if (!IsClient(LobbySession.NetRef)) return;
            if (giant.leftHand is { } left) HoldUnlessBound(left);
            if (giant.rightHand is { } right) HoldUnlessBound(right);
            if (giant.eye is { } eye) HoldUnlessBound(eye);
            OwnerChanged();
        }

        internal static void HoldUnlessBound(Mob part)
        {
            if (part is HandBase or Eye && s_constructingClientReplica == 0 && Live.Count == 0 &&
                (PartOwner(part) is not Mob parent || !MobToId.ContainsKey(parent))) return;
            if (!MobToId.TryGetValue(part, out int id) || !ReferenceEquals(Find(id), part)) Hold(part);
        }

        internal static void OwnerInitialized()
        {
            if (IsClient(LobbySession.NetRef)) OwnerChanged();
        }

        internal static void BeholderInitialized(Hook_Beholder.orig_init orig, Beholder owner)
        {
            orig(owner);
            OwnerInitialized();
        }

        internal static void OwnerChanged()
        {
            ownerChanged = true;
            s_nextOwnedReplicaRetry = 0;
        }

        internal static void OwnerBindingsReady()
        {
            if (!ownerChanged) return;
            lock (Sync)
            {
                ownerChanged = false;
                foreach (var p in Live.Values)
                    if (!BirthIsDead(p.Row.NetId)) Materialize(p);
            }
        }

        internal static void Withdraw(int id)
        {
            Live.Remove(id);
            s_clientMobLifecycle.MarkDead(s_levelIdentityToken, id);
            s_deferredOwnedReplicas.Remove(id);
            if (s_birthById.TryGetValue(id, out var birth)) birth.OwnerWaitSession = null;
        }

        internal static void Forget(Mob part) => Held.Remove(part.HashlinkPointer);

        internal static void ResetForLevelRebuild(Level? level)
        {
            // The authored Servants are initialized before entitiesPostCreate commits
            // this level. Keep their holds so MOBREG can adopt the actors in its scenes.
            List<Visibility>? retained = null;
            if (level != null)
                foreach (var (pointer, held) in Held)
                {
                    if ((held.Actor is not AmazonBase && !held.ReturnedToScene) || held.Uid != held.Actor.__uid || held.Actor.destroyed ||
                        !OnReplicaLevel(held.Actor, level)) continue;
                    (retained ??= new(3)).Add(held);
                    Held.Remove(pointer);
                }

            try { ResetMobTrackingLocked("rebuild_prepare"); }
            finally
            {
                if (retained != null)
                    foreach (var held in retained) Held[held.Actor.HashlinkPointer] = held;
            }
        }

        internal static void Reset()
        {
            bool releaseNative = (Live.Count != 0 || Held.Count != 0) && !MobSyncActive;
            foreach (var p in Live.Values)
            {
                if (releaseNative || p.SceneOwned)
                {
                    if (p.Actor is { destroyed: false, onDieDone: false } actor)
                    {
                        TryUnlockClientMobAiAuthority(actor);
                        if (releaseNative && actor is not (Dooku or DookuBeast) && actor.visible != p.NativeVisible) SetPartVisible(actor, p.NativeVisible);
                    }
                }
                else Retire(p);
            }
            Live.Clear(); Slots.Clear();
            foreach (var v in Held.Values)
                if (v.Uid == v.Actor.__uid && !v.Actor.destroyed)
                {
                    if (releaseNative || v.ReturnedToScene) RestoreHeld(v.Actor);
                    else if (v.Actor is not AmazonBase { initDone: true }) DiscardFailedOwnedReplica(v.Actor);
                }
            Held.Clear();
            ownerChanged = false;
        }
    }

    private static bool TryBindClientPublicationLocked(int id, string type, HashSet<Mob>? reserved, out Mob? actor)
    {
        if (!IsEncounterPart(type)) return TryBindPublishedNativeLocked(id, reserved, out actor);
        actor = BossPartRoster.Find(id);
        return actor != null && !actor.destroyed && OwnsPublishedBirth(id, actor) && reserved?.Contains(actor) != true;
    }

}
