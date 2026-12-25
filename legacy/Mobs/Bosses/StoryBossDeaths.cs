using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.active;
using dc.en.mob;
using dc.en.mob.boss;
using dc.achievements;
using dc.cine;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static void InstallStoryDeathHooks()
    {
        Hook__Achievements.setAchievement += Hook_StoryAchievement;
        Hook_Credits.stop += Hook_StoryCreditsStop;
        dc.en.inter.Hook_Door.unserialize += Hook_Door_unserialize;
        dc.en.inter.door.Hook_BossDoor.closeAndLock += Hook_BossDoor_closeAndLock;
        dc.en.inter.door.Hook_BossDoor.openAndUnlock += Hook_BossDoor_openAndUnlock;
        dc.en.mob.boss.death.Hook_Death.tryToPreventDeath += (orig, boss, attack, life) =>
            RecordWeaponFinish(boss, attack, () => orig(boss, attack, life));
        Hook_DookuBeast.tryToPreventDeath += (orig, boss, attack, life) =>
            RecordWeaponFinish(boss, attack, () => orig(boss, attack, life));
        Hook_Collector.tryToPreventDeath += CollectorPreventDeath;
        Hook_KingsHand.tryToPreventDeath += ThronePreventDeath;
        dc.en.mob.boss.Hook_Giant.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_KingsHand.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_Behemoth.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_Beholder.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_BeholderTtcl.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_TimeKeeper.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_MamaTick.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_GardenerBoss.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_Queen.onDie += (orig, self) => RunStoryDeath(self, () => { Bosses.QueenRevival.End(self); orig(self); });
        dc.en.mob.boss.Hook_Collector.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_Dooku.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.Hook_DookuBeast.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.boss.death.Hook_Death.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.Hook_Medusa.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.Hook_AmazonSurvival.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.Hook_AmazonTactic.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
        dc.en.mob.Hook_AmazonBrutal.onDie += (orig, self) => RunStoryDeath(self, () => orig(self));
    }

    private static void WatchHostPartLocked(Mob mob, int id)
    {
        if (!IsBossOwnedTransientPart(mob)) return;
        s_hostBossPartWatch[id] = new BossPartWatchEntry { Type = SafePartType(mob) };
        s_hasWatchedBossParts = true;
    }

    // A native override can call Mob.onDie near its beginning. Preserve base-call order
    // (owner, then attached parts), but publish only after the outer override returns.
    [ThreadStatic] private static List<Action>? s_storyDeathPublications;

    private static void RunStoryDeath(Mob self, Action native)
    {
        if (IsClient(LobbySession.NetRef) && IsSyncMob(self) && !ClientDeathAuthorized(self))
        {
            MarkSuppressedClientMobDie(self);
            return;
        }
        if (!IsHost(LobbySession.NetRef))
        {
            native();
            if (IsClient(LobbySession.NetRef)) CompleteClientBeholderDeath(self);
            return;
        }
        var parent = s_storyDeathPublications;
        var pending = parent ?? new List<Action>(4);
        var first = pending.Count;
        s_storyDeathPublications = pending;
        try { native(); }
        catch
        {
            pending.RemoveRange(first, pending.Count - first);
            throw;
        }
        finally { s_storyDeathPublications = parent; }
        if (parent == null)
            foreach (var publish in pending) publish();
    }

    // Keep orig(self) in the base hook as a direct argument load for the shrine and
    // native-fault transpilers. Only deferred publications need to capture that actor.
    private static void PublishCompletedMobDeath(Mob self, NetNode? net, int id, double x, double y,
        string type, int generation, bool boss, long killTicks)
    {
        if (s_storyDeathPublications is { } pending)
            pending.Add(() => CompleteMobDeath(self, net, id, x, y, type, generation, boss, killTicks));
        else
            CompleteMobDeath(self, net, id, x, y, type, generation, boss, killTicks);
    }

    private static void CompleteMobDeath(Mob self, NetNode? dieNet, int dieSyncId, double dieX, double dieY,
        string dieType, int identityToken, bool isBossDeathCandidate, long killTicks)
    {
        // Some multi-phase bosses route a depleted phase through onDie(), then rebuild the
        // same encounter with positive life.  That is not a victory.  Keep its authoritative
        // mapping and immediately publish the rebuilt phase instead of sending a death packet,
        // removing tracking, or reviving players early.
        if (isBossDeathCandidate)
        {
            var bossContinues = false;
            // Entity.kill calls virtual onDie while life is still positive, then zeros
            // life after it returns. A completed native death is already terminal here.
            try { bossContinues = !self.destroyed && !self.onDieDone && self.life > 0; } catch { }
            if (bossContinues)
            {
                QueueHostMobDirty(self, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                return;
            }

            // Some phase transitions destroy the depleted native object outright and rebuild
            // the encounter behind a new one, so "!destroyed" alone misreads them as a real
            // death. If a different living Level.boss carries the same stable identity, this
            // is a hand-off: publish the rebuilt phase immediately instead of a death packet.
            if (TryGetHostBossPhaseSuccessor(self, out var phaseSuccessor))
            {
                QueueHostMobDirty(phaseSuccessor, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                return;
            }
        }

        if (dieNet != null && dieNet.IsAlive && dieSyncId >= 0)
        {
            if (ReferenceEquals(dieNet, LobbySession.NetRef) && TryGetCurrentLevelIdentityToken(out var current) && current == identityToken)
            {
                lock (Sync)
                {
                    s_hostBossPartWatch.Remove(dieSyncId);
                    s_hasWatchedBossParts = s_hostBossPartWatch.Count != 0;
                    CompleteHostStoryReward(dieSyncId, currentLevel);
                    RememberHostDeathTombstoneLocked(self, dieSyncId, dieX, dieY, identityToken);
                    MobCounters.RememberDeath(currentLevel, dieSyncId, identityToken, killTicks);
                    if (dieType.Length != 0 && s_hostDeathTombstonesBySyncId.TryGetValue(dieSyncId, out var tombstone))
                        tombstone.Type = dieType;
                }

                // Authoritative death: one reliable MOBDIE path (no dual MOBEVENT|die).
                dieNet.SendMobDie(dieSyncId, dieX, dieY, identityToken, dieType);
            }
        }

        lock (Sync)
        {
            RemoveTrackedMobLocked(self, "on_die");
        }
    }

    private readonly record struct PeerHit(Mob Target, Entity? Actor, string? Source, StrikeTerms Terms);
    [ThreadStatic] private static PeerHit s_peerHit;

    private static InventItem? SourceItem(Entity source) =>
        source is Turret turret ? turret.item : (source as S_HeroWorm)?.sourceItem;

    private static string? DescribeStorySource(Mob target, AttackData? attack)
    {
        if (attack == null) return null;
        if (target is dc.en.mob.boss.death.Death)
            return attack.sourceItem?.getItemKind()?.ToString() is "SpawnCat" or "CatAttack" ? "C" : null;
        if (target is DookuBeast)
            return attack.sourceWeapon is dc.tool.weap.VampireKiller ? "V" : null;
        var source = attack.source;
        if (source is Hero hero && !hero.destroyed && hero.life > 0 && hero.hasAffect(44)) return "F";
        if (source is not (Turret or S_HeroWorm)) return null;
        return (source is Turret ? "T" : "W") + (SourceItem(source)?.permanentId ?? 0).ToString(CultureInfo.InvariantCulture);
    }

    private static Entity? PeerSourceFor(Mob target) =>
        s_peerHit.Target != null && SameActor(target, s_peerHit.Target) ? s_peerHit.Actor : null;

    internal static bool IsAuthoritativePeerAttack(Entity? target, Entity? source) =>
        target is Mob mob && PeerSourceFor(mob) is { } actor && SameActor(actor, source);

    private static Entity? ResolvePeerHitSource(Mob target, int userId, string? source)
    {
        // A hit already sent by this peer keeps its source when the avatar goes down.
        // Threat and attack targeting continue to use ResolveHostPlayerCombatEntity.
        var net = LobbySession.NetRef;
        if (!IsHost(net) || !ModEntry.TryGetClientIndex(net!.id, userId, out var index) ||
            ModEntry.clientIds[index] != userId || ModEntry.clients[index] is not { destroyed: false } peer)
            return null;
        var level = target._level;
        var peerLevel = peer._level;
        if (level == null || peerLevel == null || (!ReferenceEquals(level, peerLevel) &&
            (level.HashlinkPointer == IntPtr.Zero || level.HashlinkPointer != peerLevel.HashlinkPointer)))
            return null;
        if (target is not KingsHand || !IsSummonSource(source, out var itemId) || itemId == 0)
            return peer;

        // Permanent item IDs are scoped to a player. A replayed deployable may use the local
        // Hero as its engine parent; the inventory binding still identifies its true owner.
        var entities = level.entities;
        for (int i = 0; entities != null && i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Entity candidate ||
                (source![0] == 'T' ? candidate is not Turret : candidate is not S_HeroWorm)) continue;
            var item = SourceItem(candidate);
            if (item == null || item.permanentId != itemId || candidate.destroyed) continue;
            var owner = KingWeaponSupport.TryGetSourceByItem(item, out var avatar) ? (Entity)avatar : candidate.parent;
            if (SameActor(peer, owner)) return candidate;
        }
        return peer;
    }

    private static bool IsSummonSource(string? source, out int itemId)
    {
        itemId = 0;
        return source is { Length: > 1 } && source[0] is 'T' or 'W' &&
            int.TryParse(source.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out itemId);
    }

    private static HostStrikes.Result ReplayPeerHit(Mob mob, in PendingMobHitApply update, bool legacyFinish)
    {
        var previous = s_peerHit;
        s_peerHit = new(mob, ResolvePeerHitSource(mob, update.SourceUserId, update.Source), update.Source, update.Row.Terms);
        var replay = HostStrikes.Begin(mob, update.SourceUserId, update.Row.Seq, update.Row.Terms.Side);
        try
        {
            if (legacyFinish) TryApplyHostBossFinishingHit(mob, update.TargetMaxLife);
            else TryReplayIncomingSpecialHitReaction(mob, update.DamageHint);
            return HostStrikes.Outcome;
        }
        finally
        {
            HostStrikes.End(replay);
            s_peerHit = previous;
        }
    }

    private static bool CollectorPreventDeath(Hook_Collector.orig_tryToPreventDeath orig, Collector boss,
        AttackData attack, double previousLife)
    {
        // The remote avatar is a native KingSkin. The native predicate additionally requires
        // Hero, affect 44 and a living source. F is sampled on the original Hero before damage.
        var peer = PeerSourceFor(boss);
        bool flaskFinish = peer is KingSkin && s_peerHit.Source == "F" && SameActor(peer, attack?.source) &&
            boss.phase == 4 && peer.life > 0 && !peer.destroyed;
        bool result = orig(boss, attack, previousLife);
        if (flaskFinish) boss.onLastHit();
        return result;
    }

    private static readonly Dictionary<Mob, int> s_clientHitBeforeState = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<int, char> s_storyFinishers = new();
    private static readonly HashSet<int> s_receivedStoryRewards = new();
    private static readonly HashSet<int> s_runStoryRewards = new();
    // A reconnect can rebuild a completed room with a new ticket. Retain only
    // completed callbacks, never a live/dead decision for the next snapshot.
    private static readonly HashSet<(int Generation, int Id, string Type, NetNode.MobSpawn Spawn)> s_completedStoryBirths = new();
    private static string? s_storyRewardRun;
    private static NetNode? s_storyRewardSession;

    internal static void SelectStoryRewardRun(NetNode net, string? run)
    {
        if (string.IsNullOrEmpty(run)) return;
        if (run != s_storyRewardRun)
        {
            if (s_storyRewardRun != null) s_clientMobLifecycle.Clear();
            ResetCompletedBossRoom();
            s_completedStoryBirths.Clear();
            s_runStoryRewards.Clear();
            s_receivedStoryRewards.Clear();
            s_storyRewardRun = run;
        }
        s_storyRewardSession = net;
        s_reconcileCompletedDoors |= s_completedDoorBoss.Level != IntPtr.Zero;
    }

    internal static bool RestoreCompletedStoryDeathLocked(int generation, int id, string type, NetNode.MobSpawn spawn)
    {
        if (!spawn.Known || !s_completedStoryBirths.Contains((generation, id, type, spawn))) return false;
        s_clientMobLifecycle.MarkDead(generation, id);
        return true;
    }

    internal static void ReceiveStoryReward(int id, char marker)
    {
        if (id <= 0 || marker is not ('T' or 'W' or 'C' or 'V') || s_receivedStoryRewards.Contains(id)) return;
        bool scoped = ReferenceEquals(s_storyRewardSession, LobbySession.NetRef) && s_storyRewardRun != null;
        if (!scoped || !s_runStoryRewards.Contains(id))
        {
            GrantStoryReward(currentLevel, marker);
            if (scoped) s_runStoryRewards.Add(id);
        }
        s_receivedStoryRewards.Add(id);
    }

    private static bool ThronePreventDeath(Hook_KingsHand.orig_tryToPreventDeath orig, KingsHand boss,
        AttackData attack, double previousLife)
    {
        if (!IsHost(LobbySession.NetRef)) return orig(boss, attack, previousLife);
        var source = attack?.source;
        var kind = source is Turret ? 'T' : source is S_HeroWorm ? 'W' : '\0';
        bool missingSummon = kind == '\0' && IsAuthoritativePeerAttack(boss, source) && IsSummonSource(s_peerHit.Source, out _);
        if (missingSummon) kind = s_peerHit.Source![0];
        bool accepted = orig(boss, attack, previousLife);
        if (accepted) RecordStoryFinisher(boss, kind, missingSummon);
        return accepted;
    }

    private static bool RecordWeaponFinish(Mob boss, AttackData attack, Func<bool> native)
    {
        bool host = IsHost(LobbySession.NetRef);
        bool remote = host && IsAuthoritativePeerAttack(boss, attack?.source);
        var source = !host ? null : remote ? s_peerHit.Source : DescribeStorySource(boss, attack);
        char kind = boss is DookuBeast && source == "V" ? 'V' :
            boss is dc.en.mob.boss.death.Death && source == "C" ? 'C' : '\0';
        if (kind == 'C' && (boss._level.game.isBossRush() || boss._level.game.isTraining())) kind = '\0';
        bool accepted = RunNativeWeaponFinish(boss, attack, native);
        if (host && accepted) RecordStoryFinisher(boss, kind, remote);
        return accepted;
    }

    private static bool RunNativeWeaponFinish(Mob boss, AttackData attack, Func<bool> native)
    {
        if (boss is not DookuBeast || attack?.sourceWeapon is not dc.tool.weap.VampireKiller ||
            boss._level?.game is not { } game) return native();

        // #8900 can append a feat to an array that already holds the host's award.
        // Preserve the original attack and reconcile the native append before returning.
        try { return native(); }
        finally { ReconcileVampireKiller(game, earned: false); }
    }

    [Flags]
    private enum StoryAchievement { None = 0, VampireKiller = 1, DeathCat = 2 }

    // DCCM binds one canonical proxy to the native Game. The token can outlive that
    // proxy without keeping the disposed Game alive or repeating at a reused address.
    private static readonly ConditionalWeakTable<Game, object> s_storyGameGenerations = new();
    private static RunLaunchDescriptor? s_storyAchievementLaunch;
    private static (int Slot, int Id, (IntPtr Pointer, object? Generation) Fallback) s_storyAchievementRun;
    private static (IntPtr Pointer, object? Generation) s_storyAchievementGame;
    private static StoryAchievement s_paidStoryAchievements;
    private static bool s_earnedVampireKiller;
    private static bool s_storyCreditsStopped;

    internal static void ResetStoryAchievementRun()
    {
        s_storyAchievementLaunch = null;
        s_storyAchievementRun = default;
        s_storyAchievementGame = default;
        s_paidStoryAchievements = StoryAchievement.None;
        s_earnedVampireKiller = false;
        s_storyCreditsStopped = false;
    }

    private static bool TrySelectStoryAchievementRun(Game game)
    {
        var net = LobbySession.NetRef;
        // A guest's transport can die before the main thread handles the disconnect.
        var launch = IsHost(net) ? RunLaunchCoordinator.GetCurrentHostDescriptor() :
            net is { IsHost: false } ? RunLaunchCoordinator.GetCurrentRemoteDescriptor() : null;
        return TrySelectStoryAchievementRun(game, launch);
    }

    internal static bool TrySelectStoryAchievementRun(Game game, RunLaunchDescriptor? launch)
    {
        var instance = (game.HashlinkPointer, s_storyGameGenerations.GetOrCreateValue(game));
        var previousLaunch = s_storyAchievementLaunch;
        bool newGame = instance != s_storyAchievementGame;
        // A solo side mode can reuse the main run's save IDs. Leave its awards to
        // the native game and preserve the ledger for the resumable main run.
        if (launch == null && (newGame || previousLaunch == null) && (game.isBossRush() || game.isTraining()))
            return false;

        (int Slot, int Id, (IntPtr Pointer, object? Generation) Fallback) run = game.data is { } data
            ? (game.user?.userId ?? -1, data.curRunId, default)
            : (-1, 0, instance);
        // An imported multiplayer save can repeat the solo save's user and run IDs.
        // Losing the launch during a disconnect in the same Game retains its ledger.
        bool changedMode = newGame && (launch == null) != (previousLaunch == null);
        bool newLaunch = launch != null && previousLaunch != null && !launch.HasSameIdentity(previousLaunch);
        if (changedMode || newLaunch || run != s_storyAchievementRun)
            ResetStoryAchievementRun();
        s_storyAchievementLaunch = launch ?? s_storyAchievementLaunch;
        s_storyAchievementRun = run;
        s_storyAchievementGame = instance;
        return true;
    }

    private static void Hook_StoryAchievement(Hook__Achievements.orig_setAchievement orig, EAchievement feat, Ref<bool> display)
    {
        var award = feat switch
        {
            EAchievement.FEAT_VKILLER_KILL_DOOKU => StoryAchievement.VampireKiller,
            EAchievement.FEAT_CAT_KILL_DEATH => StoryAchievement.DeathCat,
            _ => StoryAchievement.None
        };
        if (award == StoryAchievement.None || Game.Class.ME is not { } game || !TrySelectStoryAchievementRun(game))
        {
            orig(feat, display);
            return;
        }

        if ((s_paidStoryAchievements & award) != 0) return;
        s_paidStoryAchievements |= award;
        try { orig(feat, display); }
        catch
        {
            s_paidStoryAchievements &= ~award;
            throw;
        }
    }

    private static void Hook_StoryCreditsStop(Hook_Credits.orig_stop orig, Credits credits)
    {
        var game = Game.Class.ME;
        // A guest reload can start with an older native award list after the
        // disconnect guard skipped the write. Restore any unpaid feat for the
        // final native payout, even if the wire ledger already saw the receipt.
        bool tracked = game != null && ReconcileVampireKiller(game, earned: false);
        orig(credits);
        // Credits.stop makes the last native payout before destroying the cinematic.
        if (tracked) s_storyCreditsStopped = true;
    }

    private static bool ReconcileVampireKiller(Game game, bool earned)
    {
        if (!TrySelectStoryAchievementRun(game)) return false;
        bool paid = (s_paidStoryAchievements & StoryAchievement.VampireKiller) != 0;
        bool queue = !paid && !s_storyCreditsStopped;
        s_earnedVampireKiller |= earned;
        if (game.endGameAchievements is { } awards)
        {
            bool pending = false;
            for (int i = 0; i < awards.length;)
            {
                if (awards.getDyn(i) is EAchievement.FEAT_VKILLER_KILL_DOOKU)
                {
                    s_earnedVampireKiller = true;
                    if (!queue || pending)
                    {
                        if (i == awards.length - 1) awards.pop();
                        else awards.splice(i, 1);
                        continue;
                    }
                    pending = true;
                }
                i++;
            }
            if (queue && s_earnedVampireKiller && !pending) awards.push(new EAchievement.FEAT_VKILLER_KILL_DOOKU());
        }
        if (!paid && s_storyCreditsStopped && s_earnedVampireKiller)
            Achievements.Class.setAchievement(new EAchievement.FEAT_VKILLER_KILL_DOOKU(), Ref<bool>.Null);
        return true;
    }

    // Only the native lethal callback can record eligibility. Lower case means the host
    // has no matching local summon or weapon and owes the native reward upon completion.
    private static void RecordStoryFinisher(Mob boss, char kind, bool hostOwesReward)
    {
        if (!TryGetMobSyncId(boss, out var id)) return;
        lock (Sync)
        {
            if (kind == '\0') s_storyFinishers.Remove(id);
            else s_storyFinishers[id] = hostOwesReward ? char.ToLowerInvariant(kind) : kind;
        }
    }

    internal static char StoryFinisher(int id, int generation)
    {
        lock (Sync) return s_levelIdentityToken == generation ?
            char.ToUpperInvariant(s_storyFinishers.GetValueOrDefault(id)) : '\0';
    }

    private static void CompleteHostStoryReward(int id, dc.pr.Level? level)
    {
        if (!s_storyFinishers.TryGetValue(id, out char kind) || !char.IsLower(kind)) return;
        var reward = char.ToUpperInvariant(kind);
        GrantStoryReward(level, reward);
        s_storyFinishers[id] = reward;
    }

    private static void GrantStoryReward(dc.pr.Level? level, char kind)
    {
        if (level == null && kind is 'W' or 'V') level = dc.pr.Game.Class.ME?.hero?._level;
        if (kind == 'C') Achievements.Class.setAchievement(new EAchievement.FEAT_CAT_KILL_DEATH(), Ref<bool>.Null);
        if (kind == 'V' && level?.game is { } game) ReconcileVampireKiller(game, earned: true);
        if (kind == 'T') HeadCheckHelper.Class.unlockHead("HordesZeroHood".AsHaxeString());
        if (kind == 'W' && level?.game?.user?.itemMeta is { } items)
        {
            var head = "Bitter".AsHaxeString();
            if (!items.hasUnlockedItem(head)) items.unlockItem(head);
        }
    }
}
