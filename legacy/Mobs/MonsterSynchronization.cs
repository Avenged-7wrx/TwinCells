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

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {

        private readonly ModEntry modEntry;
        private static bool s_hooksInstalled;
        private static long s_lastFrameRecoveryLogTicks;

        private static readonly object Sync = new();
        private static readonly List<Mob> trackedMobs = new();
        private static readonly Dictionary<Mob, int> trackedMobIndices = new(TrackedMobAliasCache.MapKeys.Indices);
        private static readonly Dictionary<int, Mob> IdToMob = new(TrackedMobAliasCache.MapKeys.NetIds);
        private static readonly Dictionary<Mob, int> MobToId = new(TrackedMobAliasCache.MapKeys.NetIds);
        private sealed class MobSyncAlias
        {
            public int SyncId;
            public int Generation;
        }
        private static ConditionalWeakTable<Mob, MobSyncAlias> s_mobSyncAliases = new();
        /// <summary>
        /// Host NetId allocator. Starts at 1 so wire Index 0 stays a reserved "none/invalid" sentinel
        /// and cannot be reintroduced by ghost-echo / hit-fallback rebinds after the owning mob dies.
        /// </summary>
        private static int nextRuntimeSyncId = 1;

        private static readonly Dictionary<Mob, ClientMobState> clientMobTargets = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, Entity?> clientCachedAttackTargetByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, int> hostLastSentContactTargetUserIdByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, Dictionary<string, OldSkillRun>> clientQueuedOldSkillMarkers = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, int> clientLastReportedMobLife = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<int, string> clientLastSentAffectPayloadBySyncId = new();
        private static readonly Dictionary<int, ClientDrawSentState> clientLastSentDrawStateBySyncId = new();
        private static readonly Dictionary<int, string> clientLastAppliedHostAffectPayloadBySyncId = new();
        private static readonly Dictionary<int, Mob> clientLastAppliedHostAffectMobBySyncId = new();
        private static readonly Dictionary<int, string> hostLastAppliedClientAffectPayloadBySyncId = new();
        // Affect payloads repeat heavily between state packets. Keep a small immutable-by-convention
        // cache; callers only enumerate the returned sets and never mutate them.
        private const int AffectPayloadParseCacheLimit = 256;
        private static readonly Dictionary<string, HashSet<int>> s_affectPayloadParseCache = new(StringComparer.Ordinal);
        private static readonly Queue<string> s_affectPayloadParseCacheOrder = new();
        // Affect ids that were actually created on the host from a client report. This prevents
        // a later client empty payload from pruning unrelated host/elite affects.
        private static readonly Dictionary<Mob, HashSet<int>> hostClientOwnedAffectIdsByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, string> clientLastAppliedAnimPayloadByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, (string? Group, double Frame, string? Payload, AnimInstance? Clip)> clientLastForcedBossAnimByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, double> clientLastAnimationApplyFrameByMob = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, double> clientNetworkAttackStartFrame = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<string, ParsedAnimPayload> parsedAnimPayloadCache = new(StringComparer.Ordinal);
        private static readonly Dictionary<int, string> hostMobTypeBySyncId = new();
        private static readonly Dictionary<int, HashSet<int>> hostClientInterestUsersBySyncId = new();
        private static readonly Dictionary<int, HostMobSentState> hostLastSentMobStatesBySyncId = new();
        // Latest host simulation frame accepted for each client mob position. Steam move packets are
        // intentionally unreliable and may arrive out of order; older coordinates must never rewind
        // a mob after a newer state has already been applied. Guarded by Sync.
        private static readonly Dictionary<int, double> clientLastAcceptedHostPositionFrameBySyncId = new();
        private static double s_lastHostActiveReliableKeyframeFrame = -99999.0;
        private static int s_lastHostActiveReliableKeyframeToken;
        private static double s_lastHostBossReliableKeyframeFrame = -99999.0;
        private static int s_lastHostBossReliableKeyframeToken;
        private static double s_lastHostAuthoritativeFullResyncFrame = -99999.0;
        private static int s_lastHostAuthoritativeFullResyncToken;
        private static int s_hostAuthoritativeBootstrapResyncsRemaining;
        private static readonly List<Entity> hostDetectedTargets = new();
        private static readonly List<Entity> s_clientDetectedTargetsScratch = new();
        private static readonly List<Mob> s_batchMobsScratch = new();
        private static readonly List<NetNode.MobStateSnapshot> s_batchSnapshotsScratch = new();
        private static readonly List<PendingClientAffectApply> s_clientAffectAppliesScratch = new();
        private static readonly List<PendingHostStateApply> s_hostStateAppliesScratch = new();
        private static readonly List<PendingMobHitApply> s_pendingMobHitAppliesScratch = new();
        private static readonly List<Mob> s_pendingCulledMobDeathsScratch = new();
        private static readonly List<NetNode.MobHit> s_mobHitMergeScratch = new();
        private static readonly List<PendingClientBossAttack> clientPendingBossAttacks = new();
        private static readonly List<ResolvedClientBossAttack> s_resolvedClientBossAttacksScratch = new();
        private static readonly List<NetNode.MobDraw> s_drawsScratch = new();
        private static readonly List<NetNode.MobMoveSnapshot> s_moveSnapshotsScratch = new();
        private static readonly List<Mob> s_dieVictimsScratch = new();
        private static readonly HashSet<Mob> s_dieVictimDedupScratch = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<Mob> s_usedTrackedMobsScratch = new(ReferenceEqualityComparer.Instance);
        // Incoming state/move lines can be chunked and several snapshots for the same sync id
        // may accumulate before one main-thread consume. Walk newest-to-oldest and use this set
        // so stale snapshots cannot overwrite a newer authoritative state. Guarded by Sync.
        private static readonly HashSet<int> s_latestPacketSyncIdsScratch = new();

        // Client-side deaths deferred because the mob is culled locally (far from the local hero,
        // vanilla never proximity-initialized it). Running vanilla onDie() on such a mob leaves a
        // half-started death sequence that vanilla update null-derefs a frame later (the
        // "Null access .cx" fatal when the other player kills a mob far away). The real death runs
        // in Hook_Mob_postUpdate once vanilla itself starts simulating the mob. Guarded by Sync.
        private static readonly HashSet<Mob> s_pendingCulledMobDeaths = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<Mob, double> s_pendingCulledMobDeathFirstFrame = new(ReferenceEqualityComparer.Instance);

        // Full mob-sync quiescence during level transitions: from door activation until the new
        // level's registry commit, NOTHING is applied to mobs and nothing is sent. The v0.8.25
        // crash log showed 3 seconds of move/state application to the old level's 75 mobs between
        // the door activation and the mid-load render fatal - mutating mobs the transition is
        // dismantling, behind a fading screen where none of it is visible anyway.
        private static long s_syncQuiescedUntilTicks;

        internal static void QuiesceForLevelTransition()
        {
            s_syncQuiescedUntilTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                + (long)(System.Diagnostics.Stopwatch.Frequency * 8.0);
            Log.Information("[MobSync] quiesced for level transition");
        }

        private static bool IsSyncQuiescedForTransition()
        {
            if (s_syncQuiescedUntilTicks == 0)
                return false;
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= s_syncQuiescedUntilTicks)
            {
                s_syncQuiescedUntilTicks = 0;
                Log.Information("[MobSync] quiesce window expired (timeout)");
                return false;
            }
            return true;
        }

        private static void ClearSyncQuiesceAfterRebuild()
        {
            if (s_syncQuiescedUntilTicks == 0)
                return;
            s_syncQuiescedUntilTicks = 0;
            Log.Information("[MobSync] resumed after rebuild commit");
        }
        private static int suppressMobDieSendDepth;
        private static int suppressMobHitSendDepth;

        // Ghost-mob despawn echo (host only). Tracks repeated missing_sync_id hits per syncId —
        // a client persistently hitting a mob the host no longer tracks means the client has an
        // unkillable ghost. After enough misses over enough time the host echoes an authoritative
        // life=0 state for that syncId so the client's existing forced-death path cleans it up.
        // All access guarded by Sync.
        private sealed class GhostHitMissRecord
        {
            public int Count;
            public long FirstMissTicks;
            public long LastEchoTicks;
        }

        private static readonly Dictionary<int, GhostHitMissRecord> s_ghostHitMissBySyncId = new();
        private static readonly List<NetNode.MobStateSnapshot> s_ghostDespawnEchoScratch = new();

        // Host-side rate limit for republishing authoritative state after an unresolvable client
        // hit (see RequestAuthoritativeHitReconcileLocked). Guarded by Sync.
        private static readonly Dictionary<int, long> s_lastHitReconcileTicksBySyncId = new();
        private const double HitReconcileMinIntervalSeconds = 1.0;

        private sealed class HostDeathTombstone
        {
            public int SyncId;
            public int Generation;
            public double X;
            public double Y;
            public int Dir;
            public int MaxLife;
            public string Type = string.Empty;
            public string StatePayload = string.Empty;
            public double CreatedFrame;
            public double LastSentFrame = -99999.0;
            public int SendsRemaining;
            public bool RetainUntilTtl;
        }

        private static readonly Dictionary<int, HostDeathTombstone> s_hostDeathTombstonesBySyncId = new();
        private static readonly List<HostDeathTombstone> s_hostDeathTombstoneScratch = new();
        private static readonly List<NetNode.MobStateSnapshot> s_hostDeathTombstoneStateScratch = new();
        private static readonly List<int> s_hostDeathTombstoneRemoveScratch = new();
        /// <summary>
        /// Client-side dormant tombstone: metadata-only memory of a host-owned sync id whose local
        /// replica was removed WITHOUT a host-confirmed death. Kept only on the client. When a later
        /// host packet (state/hit) misses every resolver, the tombstone lets the client recreate the
        /// replica from the host's own push data instead of silently dropping it forever. Never holds
        /// a Mob reference; never survives an authoritative MOBDIE, level reset, or generation change.
        /// </summary>
        private sealed class ClientMobTombstone
        {
            public int SyncId;
            public int Generation;
            public string Type = string.Empty;
            public double X;
            public double Y;
            public double CreatedFrame;
            public double LastSeenFrame;
            public double LastRecreateAttemptFrame = -99999.0;
            public int RecreateFailCount;
            public long OwnerWaitDeadline;
        }
        private static readonly Dictionary<int, ClientMobTombstone> s_clientMobTombstonesBySyncId = new();
        /// <summary>Diagnostic focus id for a mob desync regression.</summary>
        public const int ClientFocusDesyncSyncId = 43;
        private static int s_diagTombstoneLookups;
        private static int s_diagTombstoneHits;
        private static int s_diagResolveFails;
        private static int s_diagHitResolveFails;
        private static int s_diagMissingSyncPackets;
        private static double s_diagLastPerfFlushFrame = -99999.0;
        private static double s_diagLastResolveFailLogFrame = -99999.0;
        private static int s_diagLastResolveFailSyncId;
        private static int s_ghostHitMissGeneration;
        private const int GhostHitMissMinCount = 3;
        private const double GhostHitMissMinSeconds = 2.0;
        private const double GhostHitEchoMinIntervalSeconds = 2.0;

        private static Level? currentLevel;
        private static bool s_levelIdentityReady;
        private static int s_levelIdentityGeneration;
        private static int s_levelIdentityToken;
        private static int s_lastAmbiguousFallbackLogFrame = -99999;
        private static WeakReference<Level>? s_lastResetLevelRef;
        private static string s_lastResetLevelId = string.Empty;
        private static int s_lastResetIdentityToken;
        private static int s_lastResetTrackedCount;
        private static WeakReference<Level>? s_lastCommittedLevelRef;
        private static string s_lastCommittedLevelId = string.Empty;
        private static int s_lastCommittedIdentityToken;
        private static int s_lastCommittedTrackedCount;
        private static string s_lastIgnoredDuplicateLevelId = string.Empty;
        private static int s_lastIgnoredDuplicateIdentityToken;
        private static string s_lastResetReason = string.Empty;
        private static int forceExactNemesisTargetDepth;
        private static int clientNetworkQueuedAttackDepth;
        private static Mob? clientNetworkQueuedAttackMob;
        private static int clientNetworkAttackReplayDepth;
        private static Mob? clientNetworkAttackReplayMob;
        private static readonly HashSet<Mob> clientActiveNetworkAttackMobs = new(ReferenceEqualityComparer.Instance);
        // Direct boss skill callbacks are allowed only while an attack packet or an accepted host
        // boss animation has opened this presentation lease. Guarded by Sync.
        private static readonly HashSet<Mob> clientBossSkillCallbackLeaseMobs = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<Mob> clientAiLockedMobs = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<Mob> clientPendingSuppressedBossDies = new(ReferenceEqualityComparer.Instance);
        // Prevent repeated typed tombstones from running a native
        // final boss onDie twice and duplicating rewards/cinematics. Guarded by Sync.
        private static readonly HashSet<Mob> clientCompletedAuthoritativeBossDeaths = new(ReferenceEqualityComparer.Instance);
        private static readonly MobLifecycleLedger s_clientMobLifecycle = new();
        // Local client lethal damage is suppressed until the host confirms death. Part 17 reads this too.
        private static readonly HashSet<Mob> clientPendingSuppressedMobDies = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<int> clientAuthoritativeStateSeenSyncIds = new();
        private static readonly HashSet<Mob> s_validationSeenMobsScratch = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<int> s_validationSeenSyncIdsScratch = new();
        [ThreadStatic] private static Mob? s_confirmedClientDeath;
        // Allows host-confirmed deaths to execute vanilla onDie on clients. Without this, the
        // generic client death guard also blocked authoritative non-boss/elite deaths, leaving
        // half-dead AI and 0-HP ghosts.
        private static int authoritativeClientMobDieDepth;
        internal static int suppressClientAffectDirtyDepth;
        private const string MobSyncWorkerDisableEnv = "DCCM_MOB_SYNC_WORKER";
        private const string MobSyncAsyncInProcEnv = "DCCM_MOB_SYNC_ASYNC_INPROC";
        private static bool s_trackedMobValidationPending = true;
        private const string ExplicitEmptyStatePayloadMarker = "~";

        /// <summary>Per-type eligibility cache so IsSyncMob never allocates a string on the hot per-frame path.</summary>
        private static readonly ConcurrentDictionary<System.Type, bool> s_syncMobTypeCache = new();

        /// <summary>Thread-local reuse buffer for single-element string[] event arrays; avoids per-event GC allocation.</summary>
        [ThreadStatic]
        private static string[]? s_singleEventBuf;

        /// <summary>Thread-local reuse buffer for single-element MobEventUpdate[] arrays; avoids per-send GC allocation.</summary>
        [ThreadStatic]
        private static NetNode.MobEventUpdate[]? s_singleUpdateBuf;

        private static string[] SingleEvent(string ev)
        {
            var buf = s_singleEventBuf ??= new string[1];
            buf[0] = ev;
            return buf;
        }

        private static NetNode.MobEventUpdate[] SingleUpdate(NetNode.MobEventUpdate update)
        {
            var buf = s_singleUpdateBuf ??= new NetNode.MobEventUpdate[1];
            buf[0] = update;
            return buf;
        }

        private readonly struct PendingClientBossAttack
        {
            public readonly NetNode? Session;
            public readonly NetNode.MobAttack Attack;
            public readonly double ExpiresAtFrame;

            public PendingClientBossAttack(NetNode.MobAttack attack, double expiresAtFrame)
            {
                Session = LobbySession.NetRef;
                Attack = attack;
                ExpiresAtFrame = expiresAtFrame;
            }
        }

        private readonly struct ResolvedClientBossAttack
        {
            public readonly Mob Mob;
            public readonly NetNode.MobAttack Attack;

            public ResolvedClientBossAttack(Mob mob, NetNode.MobAttack attack)
            {
                Mob = mob;
                Attack = attack;
            }
        }

        private readonly struct ClientMobAttackIntent
        {
            public readonly string SkillId;
            public readonly bool RequiresTargetInArea;
            public readonly int? Data;
            public readonly int TargetUserId;
            public readonly int AttackDir;

            public ClientMobAttackIntent(string skillId, bool requiresTargetInArea, int? data, int targetUserId, int attackDir)
            {
                SkillId = skillId ?? string.Empty;
                RequiresTargetInArea = requiresTargetInArea;
                Data = data;
                TargetUserId = targetUserId;
                AttackDir = attackDir;
            }
        }

        private readonly struct ClientMobState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly string StatePayload;
            public readonly double Time;
            public readonly double ReceivedFrame;
            public readonly double Dx;
            public readonly double Dy;
            public readonly bool ForcePositionSnap;
            public readonly bool ForceVerticalPositionSnap;

            public ClientMobState WithHealth(int life, int maxLife) =>
                new(X, Y, Dir, life, maxLife, AnimPayload, StatePayload, Time, Dx, Dy, ReceivedFrame,
                    ForcePositionSnap, ForceVerticalPositionSnap);

            // The next fixed step places the replica at this pose.
            internal ClientMobState WithSnap(bool vertical) =>
                new(X, Y, Dir, Life, MaxLife, AnimPayload, StatePayload, Time, Dx, Dy, ReceivedFrame, true, vertical);

            public ClientMobState WithAnim(string animPayload) =>
                new(X, Y, Dir, Life, MaxLife, animPayload, StatePayload, Time, Dx, Dy, ReceivedFrame,
                    ForcePositionSnap, ForceVerticalPositionSnap);

            public ClientMobState(
                double x,
                double y,
                int dir,
                int life,
                int maxLife,
                string animPayload,
                string statePayload,
                double time = 0.0,
                double dx = 0.0,
                double dy = 0.0,
                double receivedFrame = 0.0,
                bool forcePositionSnap = false,
                bool forceVerticalPositionSnap = false)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
                Time = time;
                ReceivedFrame = receivedFrame;
                Dx = dx;
                Dy = dy;
                ForcePositionSnap = forcePositionSnap;
                ForceVerticalPositionSnap = forceVerticalPositionSnap;
            }
        }

        private readonly struct HostMobSentState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly string Type;
            public readonly string StatePayload;

            public HostMobSentState(double x, double y, int dir, int life, int maxLife, string animPayload, string type, string statePayload)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                Type = type ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingClientAffectApply
        {
            public readonly int SyncId;
            public readonly Mob Mob;
            public readonly string StatePayload;

            public PendingClientAffectApply(int syncId, Mob mob, string statePayload)
            {
                SyncId = syncId;
                Mob = mob;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingHostStateApply
        {
            public readonly int SyncId;
            public readonly Mob Mob;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly int Dir;
            public readonly string StatePayload;

            public PendingHostStateApply(int syncId, Mob mob, int life, int maxLife, int dir, string statePayload)
            {
                SyncId = syncId;
                Mob = mob;
                Life = life;
                MaxLife = maxLife;
                Dir = dir;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingMobHitApply
        {
            public readonly Mob Mob;
            public readonly int SourceUserId;
            public readonly int PreviousLife;
            public readonly int TargetLife;
            public readonly int TargetMaxLife;
            public readonly bool ForceDie;
            public readonly int SyncId;
            public readonly bool IsBoss;
            public readonly bool ReplaySpecialHit;
            public readonly double DamageHint;
            public string? Source { get; init; }
            public bool IdleAtBatchStart { get; init; }
            // The row as it came. Refusal answers a strike that the native game will not see, in its place among the others.
            internal NetNode.MobHit Row { get; init; }
            internal HitOutcome Refusal { get; init; }

            public PendingMobHitApply(Mob mob, int sourceUserId, int previousLife, int targetLife, int targetMaxLife, bool forceDie, int syncId, bool isBoss, bool replaySpecialHit, double damageHint)
            {
                Mob = mob;
                SourceUserId = sourceUserId;
                PreviousLife = previousLife;
                TargetLife = targetLife;
                TargetMaxLife = targetMaxLife;
                ForceDie = forceDie;
                SyncId = syncId;
                IsBoss = isBoss;
                ReplaySpecialHit = replaySpecialHit;
                DamageHint = double.IsFinite(damageHint) && damageHint > 0.0 ? damageHint : 0.0;
            }
        }

        internal enum HostMobSyncPriority
        {
            Active,
            MidRange,
            Dormant
        }

        private readonly struct ClientDrawSentState
        {
            public readonly bool IsOutOfGame;
            public readonly bool IsOnScreen;

            public ClientDrawSentState(bool isOutOfGame, bool isOnScreen)
            {
                IsOutOfGame = isOutOfGame;
                IsOnScreen = isOnScreen;
            }
        }

        public MobsSynchronization(ModEntry entry)
        {
            modEntry = entry;
            if (!MobUpdateRoutes.ReceiverInstalled)
            {
                EventSystem.AddReceiver(this);
                MobUpdateRoutes.ReceiverInstalled = true;
            }
        }

        public static void ClearTrackingForLevelChange()
        {
            var trackedBeforeReset = 0;
            var levelId = string.Empty;
            lock (Sync)
            {
                trackedBeforeReset = trackedMobs.Count;
                levelId = GetLevelTraceIdSafe(currentLevel);
                // Native fights can finish while either peer has disabled mob sync.
                // The old roster size cannot be a lower bound when authority returns.
                if (!MobSyncActive) s_lastCommittedTrackedCount = 0;
                ResetMobTrackingLocked("level_change_external");
            }
            try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
            MobSyncTrace.LogLevelReset("external", levelId, trackedBeforeReset);
        }

        public void OnAdvancedModuleInitializing(ModEntry entry)
        {
            if (s_hooksInstalled)
                return;

            s_hooksInstalled = true;
            entry.Logger.Information("\x1b[32m[[ModEntry.MobsSynchronization] Initializing MobsSynchronization...]\x1b[0m ");
            try
            {
                // Keep mob encoding in-process by default; worker process can increase overhead under heavy mob counts.
                Environment.SetEnvironmentVariable(MobSyncWorkerDisableEnv, "0");
                Environment.SetEnvironmentVariable(MobSyncAsyncInProcEnv, "0");
            }
            catch
            {
            }

            Hook_Level.entitiesPostCreate += Hook_Level_entitiesPostCreate;
            if (LobbySession.NetRef != null) ShaderSessionChanged();
            Hook_Level.registerEntity += Hook_Level_registerEntity;
            Hook_Level.unregisterEntity += Hook_Level_unregisterEntity;
            Hook_Level.onDispose += Hook_Level_onDispose;
            dc.en.inter.Hook_ImpAltar.onActivate += Hook_ImpAltar_onActivate;
            dc.en.inter.Hook_TrainingMobSwitch.onActivate += Hook_TrainingMobSwitch_onActivate;
            dc.en.mob.boss.Hook_Beholder.createTentacles += BossPartRoster.CreateTentacles;
            dc.en.mob.boss.Hook__BeholderTtcl.__constructor__ += BossPartRoster.ConstructTentacle;
            dc.en.mob.boss.Hook_Beholder.init += BossPartRoster.BeholderInitialized;
            dc.level.disp.Hook_Lighthouse.canBeDestroy += ModEntry.LighthouseCanDestroy;
            Hook_AmazonManager.init += (orig, owner) => { orig(owner); BossPartRoster.OwnerInitialized(); };
            Hook_DookuManager.init += (orig, owner) => { orig(owner); BossPartRoster.OwnerInitialized(); };
            dc.en.mob.boss.Hook_Giant.init += (orig, giant) => { orig(giant); BossPartRoster.GiantReady(giant); };
            GiantHands.Install();
            BossEntrance.Install();
            dc.en.mob.boss.giant.Hook_HandBase.init += (orig, hand) =>
            {
                orig(hand);
                if (hand is dc.en.mob.boss.giant.SecondaryHand && IsClient(LobbySession.NetRef)) BossPartRoster.HoldUnlessBound(hand);
            };
            dc.en.mob.boss.Hook__Dooku.create += BossPartRoster.CreateDooku;
            dc.en.mob.boss.Hook__DookuBeast.create += BossPartRoster.CreateBeast;
            dc.en.mob.Hook__AmazonSurvival.create += BossPartRoster.CreateCalliope;
            dc.en.mob.Hook__AmazonBrutal.create += (orig, level, x, y, damage, life, flee) =>
                BossPartRoster.AdmittedFactoryPart<dc.en.mob.AmazonBrutal>(level, true) ?? BossPartRoster.PrepareFactoryReturn(orig(level, x, y, damage, life, flee));
            dc.en.mob.Hook__AmazonTactic.create += (orig, level, x, y, damage, life, flee) =>
                BossPartRoster.AdmittedFactoryPart<dc.en.mob.AmazonTactic>(level, true) ?? BossPartRoster.PrepareFactoryReturn(orig(level, x, y, damage, life, flee));
            dc.en.mob.Hook_AmazonBrutal.init += BossPartRoster.InitializeBrutal;
            dc.en.mob.Hook_AmazonSurvival.init += BossPartRoster.InitializeCalliope;
            dc.en.mob.Hook_AmazonSurvival.fixedUpdate += BossPartRoster.FixedUpdateCalliope;
            dc.en.mob.Hook_AmazonBase.init += BossPartRoster.InitializeAmazonBase;
            dc.en.mob.boss.Hook_Dooku.init += (orig, part) => { if (BossPartRoster.AdmitInit(part)) orig(part); };
            dc.en.mob.boss.Hook_DookuBeast.init += (orig, part) => { if (BossPartRoster.AdmitInit(part)) orig(part); };

            Hook_Mob.setAttackTarget += Hook_Mob_setAttackTarget;
            Hook_Mob.setNemesisTarget += Hook_Mob_setNemesisTarget;
            MobUpdateRoutes.Start(this);
            Hook_Mob.onDamage += Hook_Mob_onDamage;
            Hook_Mob.onDie += Hook_Mob_onDie;
            Hook_Mob.destroy += Hook_Mob_destroy;
            InstallStoryDeathHooks();
            Hook_Mob.beforeTryToPreventDeath += Hook_Mob_beforeTryToPreventDeath;
            Hook_Mob.contactAttack += Hook_Mob_contactAttack;
            Hook_Mob.onTouch += Hook_Mob_onTouch;
            Hook_Mob.queueAttack += Hook_Mob_queueAttack;
            Hook_OldSkill.prepare += Hook_OldSkill_prepare;
            Hook_OldSkill.execute += Hook_OldSkill_execute;
            Hook_OldMobSkill.prepareOnOwnerTarget += Hook_OldMobSkill_prepareOnOwnerTarget;
            Hook_OldMobSkill.execute += Hook_OldMobSkill_execute;
            Hook_MobSkill.execute += Hook_MobSkill_execute;
            Hook_Entity.setAffectS += Hook_Entity_setAffectS_MobSync;
            Hook_Entity.addTimeToAffect += Hook_Entity_addTimeToAffect_MobSync;
            Hook_Entity.removeAffects += Hook_Entity_removeAffects_MobSync;
            Hook_Entity.removeAllAffects += Hook_Entity_removeAllAffects_MobSync;

            // Boss-specific adapters for state the generic mob/boss pipeline structurally cannot
            // carry (see BeholderArenaSync). Installed last and self-guarded, so a binding mismatch
            // for one boss cannot prevent the generic hooks above from being active.
            BeholderArenaSync.InstallHooks();
            CombatWire.Installed(CombatWire.Mobs);
        }

        // Keep the receiver's three delegates stable. Only Boot.update, before vanilla starts the
        // next batch of fixed steps, mutates these subscriptions. NetRef can change on a worker.
        // Keep receiver registration here too, so the member count before OptClient's
        // pinned IsSyncMobByType lambda remains unchanged.
        internal static class MobUpdateRoutes
        {
            private static Route<Hook_Mob.hook_preUpdate>? pre;
            private static Route<Hook_Mob.hook_fixedUpdate>? step;
            private static Route<Hook_Mob.hook_postUpdate>? post;
            private static int owner;
            internal static bool ReceiverInstalled;

            internal static void Start(MobsSynchronization receiver)
            {
                pre = new(nameof(Hook_Mob.preUpdate), receiver.Hook_Mob_preUpdate, static h => Hook_Mob.preUpdate += h);
                step = new(nameof(Hook_Mob.fixedUpdate), receiver.Hook_Mob_fixedupdate, static h => Hook_Mob.fixedUpdate += h);
                post = new(nameof(Hook_Mob.postUpdate), receiver.Hook_Mob_postUpdate, static h => Hook_Mob.postUpdate += h);
            }

            internal static void Reconcile()
            {
                if (pre == null) return; // optional module
                int thread = Environment.CurrentManagedThreadId;
                if (owner == 0) owner = thread;
                if (thread != owner) return;

                var net = LobbySession.NetRef;
                bool live = net != null && net.IsAlive;
                pre.Set(live);
                step!.Set(live && !net!.IsHost);
                post!.Set(live);
                if (live) return;

                // Preserve the no-session repair from Hook_Mob_preUpdate even with no subscribers.
                lock (Sync)
                {
                    if (trackedMobs.Count > 0 || currentLevel != null)
                        ResetMobTrackingLocked("pre_update_net_unavailable");
                }
            }

            private sealed class Route<T>(string name, T handler, Action<T> add) where T : Delegate
            {
                private bool installed, removePending;

                internal void Set(bool needed)
                {
                    if (!removePending && installed == needed) return;
                    if ((removePending || installed) && !Remove()) return;
                    if (!needed) return;

                    // A transient failure at the role boundary should not cost the first fixed
                    // step. Retry once here, then leave any further recovery to the next Boot.
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        try { TwinCells.Platform.NativeHookRoutes.Track(handler); }
                        catch (Exception) { continue; }
                        try
                        {
                            add(handler);
                            installed = true;
                            return;
                        }
                        catch (Exception)
                        {
                            // Even an accessor that threw after adding must not leave a duplicate.
                            if (!Remove()) return;
                        }
                        finally { TwinCells.Platform.NativeHookRoutes.Track(null); }
                    }
                }

                private bool Remove()
                {
                    removePending = true;
                    try
                    {
                        // Same cold event lookup as HookHub. Keep the existing typed GameProxy
                        // additions and do not introduce new proxy member dependencies.
                        typeof(Hook_Mob).GetEvent(name)!.RemoveEventHandler(null, handler);
                        installed = removePending = false;
                        return true;
                    }
                    catch (Exception) { return false; }
                }
            }
        }

        void IOnFrameUpdate.OnFrameUpdate(double dt)
        {
            try
            {
                OnFrameUpdateCore(dt);
            }
            catch (Exception ex)
            {
                // A malformed/stale packet or a weapon-specific Hashlink wrapper exception must not
                // escape the frame receiver and close the entire game. Preserve the mob registry,
                // discard only transient network work, and let the periodic host full-resync heal it.
                try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }

                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var minTicks = System.Diagnostics.Stopwatch.Frequency * 3L;
                if (s_lastFrameRecoveryLogTicks == 0 || now - s_lastFrameRecoveryLogTicks >= minTicks)
                {
                    s_lastFrameRecoveryLogTicks = now;
                    modEntry.Logger.Warning(ex, "[MobSync] frame exception contained; transient queues cleared for recovery");
                }
                return;
            }

            // Both the host and guest consumers have returned. A receive failure
            // here must not clear newly arrived mob work through mob recovery.
            if (TwinCells.Platform.SwitchTable.Receive.FenceLoop)
            {
                try { MainThreadPump.ContinueAfterLootFence(); }
                catch (Exception ex) { modEntry.Logger.Warning(ex, "[MobSync] loot fence retry failed"); }
            }
        }

        internal void OnFrameUpdateCore(double dt)
        {
            ClientMobDraw.RetryCleanup(); // Cleanup can outlive the render adapter.
            if (!MobSyncActive)
            {
                if (LobbySession.NetRef is { LootEffectsPending: not null } shared) shared.DiscardDisabledLootMobs();
                lock (Sync)
                {
                    if (trackedMobs.Count > 0)
                        ResetMobTrackingLocked("frame_update_sync_disabled");
                }
                return;
            }

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return;

            if (s_levelIdentityReady) MobCounters.Frame(currentLevel);
            if (IsHost(net))
            {
                // These recovery routines already existed in the working-sync source but were
                // never connected to the frame loop. Run the one-shot player-target repair before
                // processing/sending mob state so enemies cannot keep a destroyed remote GhostKing
                // as their attack or nemesis target after a door, sublevel or boss-cell reload.
                RunHostPlayerCombatStateRepairIfPending();

                var consumeStart = RuntimeHitchWatch.Start();
                RunHostIncomingFrameConsume(net);
                var consumeMs = RuntimeHitchWatch.GetElapsedMilliseconds(consumeStart);
                if (consumeMs >= RuntimeHitchWatch.MobSyncConsumeSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.HostConsume", consumeMs, BuildRuntimeQueueDetails());

                // Must run before the dirty flush: vanilla culls enemies against the HOST's hero, so
                // this is the only thing that keeps a mob standing next to the second player awake
                // and able to acquire it. Anything it activates streams out on this same frame.
                RunHostRemotePlayerActivationPass(net);

                var flushStart = RuntimeHitchWatch.Start();
                FlushHostDirtyMobQueue(net);
                ScanHostBossPartDespawns(net);
                FlushHostMobRegistry(net);
                FlushHostPriorityResync(net);
                FlushHostDeathTombstoneResends(net);
                var flushMs = RuntimeHitchWatch.GetElapsedMilliseconds(flushStart);
                if (flushMs >= RuntimeHitchWatch.MobSyncFlushSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.HostFlush", flushMs, BuildRuntimeQueueDetails());
                FrameCounters.MobSync(consumeMs, flushMs);

                MobSyncTrace.FlushPerformance("host");

                return;
            }

            if (IsClient(net))
            {
                var consumeStart = RuntimeHitchWatch.Start();
                RunClientIncomingFrameConsume(net);
                FlushPendingClientAuthoritativeDeaths();
                var consumeMs = RuntimeHitchWatch.GetElapsedMilliseconds(consumeStart);
                if (consumeMs >= RuntimeHitchWatch.MobSyncConsumeSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.ClientConsume", consumeMs, BuildRuntimeQueueDetails());

                var flushStart = RuntimeHitchWatch.Start();
                FlushClientDirtyMobQueue(net);
                var flushMs = RuntimeHitchWatch.GetElapsedMilliseconds(flushStart);
                if (flushMs >= RuntimeHitchWatch.MobSyncFlushSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.ClientFlush", flushMs, BuildRuntimeQueueDetails());
                FrameCounters.MobSync(consumeMs, flushMs);

                MobCounters.Replicas.Set(trackedMobs.Count);
                MobSyncTrace.FlushPerformance("client");
            }
        }

        private static bool IsHost(NetNode? net) => net != null && net.IsAlive && net.IsHost;
        private static bool IsClient(NetNode? net) => net != null && net.IsAlive && !net.IsHost;

        private static string GetLevelTraceIdSafe(Level? level)
        {
            if (level == null)
                return string.Empty;

            try
            {
                return level.map?.id?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int GetEntityCountSafe(Level? level)
        {
            try
            {
                return level?.entities?.length ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        private static string GetLevelRuntimeKey(Level? level)
        {
            if (level == null)
                return string.Empty;

            try
            {
                return RuntimeHelpers.GetHashCode(level).ToString("X8", CultureInfo.InvariantCulture);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool TryGetAuthoritativeGameplayLevel(out Level? level, out string source)
        {
            level = null;
            source = string.Empty;

            try
            {
                var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                var heroLevel = localHero?._level;
                if (heroLevel != null)
                {
                    level = heroLevel;
                    source = "hero";
                    return true;
                }
            }
            catch
            {
            }

            try
            {
                var game = dc.pr.Game.Class.ME;
                var currentGameLevel = game?.curLevel;
                if (currentGameLevel != null)
                {
                    level = currentGameLevel;
                    source = "game";
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool DoesLevelMatchIdentity(Level? candidateLevel, int candidateIdentityToken, Level? authoritativeLevel)
        {
            if (candidateLevel == null || authoritativeLevel == null || candidateIdentityToken <= 0)
                return false;

            if (ReferenceEquals(candidateLevel, authoritativeLevel))
                return true;

            var candidateLevelId = GetLevelTraceIdSafe(candidateLevel);
            var authoritativeLevelId = GetLevelTraceIdSafe(authoritativeLevel);
            if (!string.IsNullOrEmpty(candidateLevelId) &&
                !string.IsNullOrEmpty(authoritativeLevelId) &&
                !string.Equals(candidateLevelId, authoritativeLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var authoritativeIdentityToken = ComputeLevelIdentityToken(authoritativeLevel);
            return authoritativeIdentityToken > 0 && authoritativeIdentityToken == candidateIdentityToken;
        }

        private static bool DoesStoredIdentityMatchLevel(string storedLevelId, int storedIdentityToken, Level? authoritativeLevel)
        {
            if (authoritativeLevel == null ||
                storedIdentityToken <= 0 ||
                string.IsNullOrEmpty(storedLevelId))
            {
                return false;
            }

            var authoritativeLevelId = GetLevelTraceIdSafe(authoritativeLevel);
            if (string.IsNullOrEmpty(authoritativeLevelId) ||
                !string.Equals(storedLevelId, authoritativeLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var authoritativeIdentityToken = ComputeLevelIdentityToken(authoritativeLevel);
            return authoritativeIdentityToken > 0 && authoritativeIdentityToken == storedIdentityToken;
        }

        private static bool TryGetTrackedWeakReferenceTargetLocked(WeakReference<Level>? reference, out Level? level)
        {
            level = null;
            return reference != null &&
                   reference.TryGetTarget(out level) &&
                   level != null;
        }

        private static string GetLastResetLevelRuntimeKeyLocked()
        {
            return TryGetTrackedWeakReferenceTargetLocked(s_lastResetLevelRef, out var level)
                ? GetLevelRuntimeKey(level)
                : string.Empty;
        }

        private static string GetLastCommittedLevelRuntimeKeyLocked()
        {
            return TryGetTrackedWeakReferenceTargetLocked(s_lastCommittedLevelRef, out var level)
                ? GetLevelRuntimeKey(level)
                : string.Empty;
        }

        private static void RememberCommittedRebuildLocked(Level? level, int identityToken, int trackedCount)
        {
            s_lastCommittedLevelRef = level == null ? null : new WeakReference<Level>(level);
            s_lastCommittedLevelId = GetLevelTraceIdSafe(level);
            s_lastCommittedIdentityToken = identityToken;
            s_lastCommittedTrackedCount = trackedCount;
            s_lastIgnoredDuplicateLevelId = string.Empty;
            s_lastIgnoredDuplicateIdentityToken = 0;
        }

        private static bool ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(Level? level, int candidateIdentityToken)
        {
            if (level == null ||
                candidateIdentityToken <= 0 ||
                !s_levelIdentityReady ||
                currentLevel == null ||
                trackedMobs.Count <= 0)
            {
                return false;
            }

            var candidateLevelId = GetLevelTraceIdSafe(level);
            if (string.IsNullOrEmpty(candidateLevelId))
                return false;

            var currentLevelId = GetLevelTraceIdSafe(currentLevel);
            if (!string.Equals(currentLevelId, candidateLevelId, StringComparison.Ordinal))
                return false;

            if (s_levelIdentityToken != candidateIdentityToken)
                return false;

            return s_lastCommittedIdentityToken == candidateIdentityToken &&
                   s_lastCommittedTrackedCount > 0 &&
                   string.Equals(s_lastCommittedLevelId, candidateLevelId, StringComparison.Ordinal);
        }

        private static bool TryIgnoreCommittedIdentityEntitiesPostCreate(Level? level)
        {
            var candidateIdentityToken = ComputeLevelIdentityToken(level);
            var levelId = GetLevelTraceIdSafe(level);
            var levelKey = GetLevelRuntimeKey(level);
            var entityCount = GetEntityCountSafe(level);
            var role = MobSyncNetRoleForTrace(LobbySession.NetRef);
            var trackedCurrent = 0;
            var currentLevelKey = string.Empty;
            var shouldLog = false;

            lock (Sync)
            {
                if (!ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(level, candidateIdentityToken))
                    return false;

                trackedCurrent = trackedMobs.Count;
                currentLevelKey = GetLevelRuntimeKey(currentLevel);
                shouldLog = s_lastIgnoredDuplicateIdentityToken != candidateIdentityToken ||
                            !string.Equals(s_lastIgnoredDuplicateLevelId, levelId, StringComparison.Ordinal);
                if (shouldLog)
                {
                    s_lastIgnoredDuplicateIdentityToken = candidateIdentityToken;
                    s_lastIgnoredDuplicateLevelId = levelId;
                }
            }

            if (shouldLog)
            {
                MobSyncTrace.LogEntitiesPostCreateDuplicateIgnored(
                    role,
                    levelId,
                    levelKey,
                    entityCount,
                    trackedCurrent,
                    candidateIdentityToken,
                    currentLevelKey);
            }

            return true;
        }

        private static bool TryGetCurrentLevelIdentityToken(out int identityToken)
        {
            lock (Sync)
            {
                return TryGetCurrentLevelIdentityTokenLocked(out identityToken);
            }
        }

        private static bool TryGetCurrentLevelIdentityTokenLocked(out int identityToken)
        {
            identityToken = s_levelIdentityToken;
            return s_levelIdentityReady &&
                   currentLevel != null &&
                   identityToken > 0;
        }

        private static bool IsPacketGenerationCurrentLocked(int packetGeneration)
        {
            return packetGeneration > 0 &&
                   TryGetCurrentLevelIdentityTokenLocked(out var currentGeneration) &&
                   packetGeneration == currentGeneration;
        }

        private static bool ShouldAcceptPacketGenerationLocked(int packetGeneration, ref int rejectedCount, ref int rejectedGeneration)
        {
            if (IsPacketGenerationCurrentLocked(packetGeneration))
                return true;

            rejectedCount++;
            if (rejectedGeneration == 0)
                rejectedGeneration = packetGeneration;
            return false;
        }

        private static void LogRejectedPacketGeneration(string context, int rejectedCount, int rejectedGeneration)
        {
            if (rejectedCount <= 0)
                return;

            int currentGeneration;
            lock (Sync)
            {
                currentGeneration = s_levelIdentityToken;
            }

            MobSyncTrace.LogPacketGenerationRejected(context, rejectedGeneration, currentGeneration, rejectedCount);
        }

        internal static int ComputeLevelIdentityToken(Level? level)
        {
            if (level == null)
                return 0;

            const uint offset = 2166136261;
            const uint prime = 16777619;
            var hash = offset;

            try
            {
                AppendStableHash(ref hash, level.map?.id?.ToString());
            }
            catch
            {
            }

            try
            {
                var mapSeed = level.map?.seed ?? 0.0;
                var seedBits = BitConverter.DoubleToInt64Bits(mapSeed);
                hash ^= (uint)(seedBits & uint.MaxValue);
                hash *= prime;
                hash ^= (uint)((seedBits >> 32) & uint.MaxValue);
                hash *= prime;
            }
            catch
            {
            }

            var token = (int)(hash & 0x7fffffff);
            return token == 0 ? 1 : token;
        }

        private static void AppendStableHash(ref uint hash, string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            const uint prime = 16777619;
            for (int i = 0; i < value.Length; i++)
            {
                hash ^= value[i];
                hash *= prime;
            }
        }

        private static void Hook_Level_entitiesPostCreate(Hook_Level.orig_entitiesPostCreate orig, Level self)
        {
            var levelId = GetLevelTraceIdSafe(self);
            var levelKey = GetLevelRuntimeKey(self);
            var entityCount = GetEntityCountSafe(self);
            var net = LobbySession.NetRef;
            var role = MobSyncNetRoleForTrace(net);
            var trackedBefore = 0;
            var currentLevelKey = string.Empty;
            var currentIdentityToken = 0;
            var identityReady = false;
            var lastResetReason = string.Empty;
            var shouldSuppressEnteredLog = false;
            lock (Sync)
            {
                trackedBefore = trackedMobs.Count;
                currentLevelKey = GetLevelRuntimeKey(currentLevel);
                currentIdentityToken = s_levelIdentityToken;
                identityReady = s_levelIdentityReady;
                lastResetReason = s_lastResetReason;
                shouldSuppressEnteredLog = ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(
                    self,
                    ComputeLevelIdentityToken(self));
            }

            if (!shouldSuppressEnteredLog)
            {
                MobSyncTrace.LogEntitiesPostCreateHookEntered(
                    role,
                    levelId,
                    levelKey,
                    entityCount,
                    trackedBefore,
                    currentLevelKey,
                    identityReady,
                    currentIdentityToken,
                    lastResetReason);
            }

            orig(self);

            if (!insideLevelFactory && IsClient(net))
                PrepareClientLevel(dc.Main.Class.ME);
            RoomCreated?.Invoke(self);

            if (TryIgnoreCommittedIdentityEntitiesPostCreate(self))
                return;

            // Level disposal already clears the previous level's queues, and every mob packet is
            // fenced by the committed level-generation token. Clearing here used to discard the
            // first valid bootstrap chunks that arrived while a client was finishing level load.
            RebuildMobArray(self);

            // Native entitiesPostCreate rewrites mob HP (difficulty, affixes, etc.) which overwrites
            // the multiplier we applied in registerEntity.  Re-apply it now that the mob is fully set up.
            ApplyHpMultiplierToTrackedMobs();
        }

        private static void Hook_Level_registerEntity(Hook_Level.orig_registerEntity orig, Level self, Entity clid)
        {
            if (s_constructingClientReplica != 0 && clid is Mob constructed)
                s_registeredReplica ??= constructed;
            orig(self, clid);

            // Do not write an empty groupName into every vanilla entity. The current game build
            // can legitimately register sprites before their animation group is assigned. Only
            // validate the multiplayer-created KingSkin, and repair it through the animation API.
            if (clid is DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing registeredKing)
                ModEntry.EnsureGhostKingRenderSafe(registeredKing, "Level.registerEntity", detachForTransition: false);

            if (IsClient(LobbySession.NetRef))
            {
                if (clid is dc.en.AmazonManager or dc.en.DookuManager or dc.en.mob.boss.Beholder or dc.en.mob.boss.Giant)
                    BossPartRoster.OwnerChanged();
                if (clid is Mob child && BossPartRoster.IsPart(child))
                {
                    // Entity.new registers before assigning visible and before initGfx. Hold a
                    // fresh slot at the end of native init. A re-registration can already be live.
                    if (child.initDone && (child is dc.en.mob.boss.giant.HandBase or dc.en.mob.boss.giant.Eye || s_constructingClientReplica == 0))
                        BossPartRoster.HoldUnlessBound(child);
                    return;
                }
            }
            if (clid is not Mob mob)
                return;

            if (s_dormantRuntime.Count != 0 && s_dormantRuntime.TryGetValue(mob.HashlinkPointer, out var held) &&
                held.Uid == mob.__uid && held.Level.HashlinkPointer == self.HashlinkPointer)
            {
                int index = DetachDormantRuntime(mob, self);
                if (held.Index < 0 && index >= 0) s_dormantRuntime[mob.HashlinkPointer] = held with { Index = index };
                return;
            }

            // Entity.set_level calls Level.registerEntity before assigning Entity._level.
            // The constructor has assigned its uid and cell, but Mob.init has not populated its loot.
            if (s_constructingClientReplica == 0 && mob._level == null && MobSyncActive && LobbySession.NetRef is { } registering)
            {
                lock (Sync)
                {
                    ObserveMobRegistrationLocked(self, mob);
                    // #790 writes _level after this hook. Even a sleeping summon with no
                    // affect callbacks or first preUpdate must get an ID once initialized.
                    if (IsHost(registering) && IsLevelIdentityReadyLocked(self)) s_hostRegistrations.Add(mob);
                    if (IsClient(registering) && s_finishedRuntimeBirths.Count != 0) s_encounterRegistrations.Add(mob);
                }
                return;
            }

            if (!IsSyncMob(mob))
                return;

            // Scale HP for later-spawned mobs (entitiesPostCreate already ran, won't run again).
            BossHpScaling.ScaleForMultiplayer(mob);

            var registerSyncId = -1;
            var registerLocalIndex = -1;
            var shouldQueueInitialSync = false;
            var registerDeferred = false;

            lock (Sync)
            {
                if (s_constructingClientReplica == 0 && LobbySession.NetRef is { } session)
                {
                    ObserveMobRegistrationLocked(self, mob);
                    if (IsClient(session) && s_finishedRuntimeBirths.Count != 0)
                        s_encounterRegistrations.Add(mob);
                    if (IsClient(session) && !MobToId.ContainsKey(mob) && !TryClientPointerOwner(mob, out _)) return;
                }
                if (!IsLevelIdentityReadyLocked(self))
                {
                    registerDeferred = true;
                }
                else
                {
                    if (FindTrackedMobIndexLocked(mob) >= 0)
                        return;

                    if (!TryGetMobSyncId(mob, out registerSyncId))
                    {
                        return;
                    }

                    registerLocalIndex = AddTrackedMobLocked(mob);
                    shouldQueueInitialSync = registerLocalIndex >= 0;
                }
            }

            if (registerDeferred)
            {
                MobSyncTrace.LogDeferredMobRegistration(
                    LobbySession.NetRef?.IsHost == true ? "host" : (LobbySession.NetRef?.IsAlive == true ? "client" : "none"),
                    GetLevelTraceIdSafe(self),
                    BuildMobStateTypeSignature(mob));
                return;
            }

            var regNet = LobbySession.NetRef;
            var regRole = regNet == null || !regNet.IsAlive ? "none" : (regNet.IsHost ? "host" : "client");
            if (registerLocalIndex >= 0)
                MobSyncTrace.LogRegisterTracked(regRole, registerSyncId, registerLocalIndex, BuildMobStateTypeSignature(mob));

            if (shouldQueueInitialSync)
            {
                MobSyncTrace.LogMobSpawnRegistered(regRole, registerSyncId, BuildMobStateTypeSignature(mob));
                QueueInitialMobSync(mob);
            }
        }

        private static void Hook_Level_unregisterEntity(Hook_Level.orig_unregisterEntity orig, Level self, Entity clid)
        {
            // Hero.clean detaches a live hero before Game.initHero changes teams.
            // GC unregisters after dispose instead. Never re-enable a disposed body.
            if (clid is Hero { _targetable: false, _team: { } team } hero)
            {
                if (hero.destroyed) team.removeMember(hero); // #4475 does nothing if #866 already removed it.
                else if (ModEntry.IsLocalPlayerDowned()) hero._targetable = true;
            }
            TwinCells.Difficulty.CoopDifficultyHooks.ForgetDestroyedHealth(clid);
            if (clid is dc.en.mob.boss.Beholder owner && IsClient(LobbySession.NetRef))
                RetireClientBeholderTentacles(self, owner);
            if (clid is dc.en.mob.boss.BeholderTtcl { destroyed: true } tentacle && IsClient(LobbySession.NetRef))
                tentacle.bldr = null;

            if (clid is dc.en.AmazonManager or dc.en.DookuManager or dc.en.mob.boss.Giant or dc.en.mob.boss.Beholder && IsClient(LobbySession.NetRef))
            {
                lock (Sync) BossPartRoster.RetireOwner(clid);
            }
            var mob = clid as Mob;
            if (mob != null)
            {
                lock (Sync)
                {
                    if (mob.destroyed)
                    {
                        ForgetNativeBirthLocked(mob);
                        if (BossPartRoster.IsPart(mob)) BossPartRoster.Forget(mob);
                    }
                    if (ShouldRetainMobSyncIdOnTemporaryUnregisterLocked(self, mob))
                    {
                        if (MobToId.TryGetValue(mob, out var retainedSyncId))
                            LogFocusSyncLifecycleLocked(retainedSyncId, "UNREGISTER_RETAINED", "temporary_unregister");
                        DetachTrackedMobForTemporaryUnregisterLocked(mob);
                    }
                    else
                    {
                        // The full removal path wipes MobToId/IdToMob. Capture the sync id and, when
                        // the removal is NOT a host-confirmed death, remember it as a dormant
                        // client tombstone so a later host state/hit can still recreate the replica.
                        if (!MobToId.ContainsKey(mob))
                            LogFocusUnregisterWithoutMappingLocked(mob);
                        RemoveTrackedMobLocked(mob, "unregister_entity");
                    }
                }
            }

            orig(self, clid);
        }

        private static void Hook_Level_onDispose(Hook_Level.orig_onDispose orig, Level self)
        {
            var trackedBeforeReset = 0;
            var levelId = string.Empty;
            lock (Sync)
            {
                trackedBeforeReset = trackedMobs.Count;
                levelId = GetLevelTraceIdSafe(self);
                ResetMobTrackingLocked("level_dispose_before_orig");
            }
            try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
            MobSyncTrace.LogLevelReset("dispose", levelId, trackedBeforeReset);
            // Homunculus.dispose writes hero.controller.manualLock with no null check. Heal and
            // pre-dispose Homunculi before the native Level.onDispose → runEntitiesGC path.
            try { ModEntry.PrepareLevelProcessTeardown(self, "level_dispose_before"); } catch { }

            LevelIdCache.Clear();
            try { orig(self); }
            finally { LevelIdCache.Clear(); } // Native teardown may re-enter a presentation hook.

            lock (Sync)
            {
                ResetMobTrackingLocked("level_dispose_after_orig");
            }
        }

        internal void Hook_Mob_preUpdate(Hook_Mob.orig_preUpdate orig, Mob self)
        {
            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            var isClient = IsClient(net);
            
            if (!isHost && !isClient)
            {
                lock (Sync)
                {
                    if (trackedMobs.Count > 0 || currentLevel != null)
                        ResetMobTrackingLocked("pre_update_net_unavailable");
                }
                orig(self);
                return;
            }

            var isSyncMob = IsSyncMob(self);
            if (isSyncMob)
                EnsureMobTracked(self);

            if (isClient && isSyncMob)
                UpdateClientMobAiAuthority(self);

            if (isHost && isSyncMob)
                TryMaintainHostBossSurvivorTarget(self);

            if (isHost && isSyncMob)
                TryApplyHostClientVisibilityInterest(self);

            orig(self);

            // Vanilla gets the first chance to update its behavior tree. Only afterward fill a
            // genuinely missing immediate target; never unlock/wake/rewrite elite state here.
            if (isHost && isSyncMob)
                TryAssignHostAttackTarget(self);

        }

        private void Hook_Mob_fixedupdate(Hook_Mob.orig_fixedUpdate orig, Mob self)
        {
            var net = LobbySession.NetRef;
            if (IsClient(net) && IsSyncMob(self))
            {
                self = KnownReplica(self);
                if (self is dc.en.mob.AmazonTactic sister) BossPartRoster.ReadyForSecondFight(sister, null);
                var smoke = EndForTheHost(self);
                try { RunReplicaStep(orig, self); }
                finally
                {
                    if (smoke.Point is { } place)
                    {
                        place.cx = smoke.X;
                        place.cy = smoke.Y;
                    }
                }
                ApplyInterpolatedState(self);
                return;
            }

            orig(self);
        }

        private void Hook_Mob_postUpdate(Hook_Mob.orig_postUpdate orig, Mob self)
        {
            var net = LobbySession.NetRef;
            var isHost = IsHost(net);
            
            if (!isHost)
            {
                using (new MobCode(self)) orig(self);
                if (IsClient(net) && IsSyncMob(self))
                {
                    self = KnownReplica(self);
                    if (TryRunPendingCulledMobDeath(self))
                        return;

                    ObserveClientMobForDirtyQueue(self);
                    ApplyClientAnimationStateBeforeUpdate(self);
                    if (IsClientNetworkAttackActive(self))
                        TryRepairClientMobAttackTarget(self);
                }

                return;
            }

            orig(self);
            if (IsSyncMob(self))
            {
                // The host is the authoritative vanilla simulation. Observe what vanilla produced,
                // but never unlock/wake/move the mob merely because a network watchdog thinks it is
                // stationary. That kind of recovery can corrupt legitimate elite/teleport/skill
                // phases and makes enemy behavior depend on synchronization timing.
                ObserveHostMobForDirtyQueue(self);
            }
        }

        private static string MobSyncNetRoleForTrace(NetNode? net) =>
            net == null || !net.IsAlive ? "none" : (net.IsHost ? "host" : "client");

        internal static bool IsDamageFromLocalPlayer(AttackData attack)
        {
            if (attack == null)
                return false;

            var localHero = (Entity?)(ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance);
            var gameHero = (Entity?)ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero == null && gameHero == null)
                return false;

            try
            {
                var source = attack.source;
                if (source is dc.en.pet.PetMob pet)
                {
                    // A hostile replica can have the local hero as its engine parent.
                    // It is already simulated by the host, even if it carries a pet item.
                    if (IsSyncMob(pet)) return false;
                    // The native claw hit carries the pet and its item, not the Hero.
                    // A replayed peer item can have the local Hero as its engine parent.
                    var owner = KingWeaponSupport.TryGetSourceByItem(attack.sourceItem, out var avatar)
                        ? (Entity)avatar : pet.parent;
                    return IsSameEntityForDamage(owner, localHero) || IsSameEntityForDamage(owner, gameHero);
                }
                if (IsLocalPlayerDamageSource(source, localHero, gameHero))
                    return true;

                // The hero's pets and the Decoy attack under their own name (AttackUtils.createFromHeroItem(actor,
                // item, dmg)); their constructors store the owner in Entity.parent. Since crash fix 1 K1 they are
                // not sync mobs, so only the owner's peer simulates them: a hit by the local player's own actor is
                // that player's damage intent and must reach the host like the hero's own. A sync mob (a host-owned
                // replica) never qualifies, because the host already simulates its hits.
                if (source is Mob actor)
                {
                    var owner = (Entity?)actor.parent;
                    if (owner != null && IsLocalPlayerDamageSource(owner, localHero, gameHero) && !IsSyncMob(actor))
                        return true;
                }
            }
            catch
            {
            }

            try
            {
                var carrier = attack.carrier;
                if (IsLocalPlayerDamageSource(carrier, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                var sourceWeapon = attack.sourceWeapon;
                if (sourceWeapon == null)
                    return false;

                var owner = (Entity?)sourceWeapon.owner;
                if (IsLocalPlayerDamageSource(owner, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                InventItem sourceItem;
                try
                {
                    sourceItem = attack.sourceItem;
                }
                catch
                {
                    sourceItem = null!;
                }

                if (sourceItem != null &&
                    KingWeaponSupport.TryGetSourceByItem(sourceItem, out var kingSkin) &&
                    kingSkin != null &&
                    !IsKnownRemoteClientEntity(kingSkin))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static bool IsLocalPlayerDamageSource(Entity? source, Entity? localHero, Entity? gameHero)
        {
            if (source == null)
                return false;

            if (source is dc.en.active.Turret or dc.en.mob.S_HeroWorm)
            {
                var item = SourceItem(source);
                if (item != null && KingWeaponSupport.TryGetSourceByItem(item, out var remote) && IsKnownRemoteClientEntity(remote))
                    return false;
                return IsSameEntityForDamage(source.parent, localHero) || IsSameEntityForDamage(source.parent, gameHero);
            }
            if (localHero != null && IsSameEntityForDamage(source, localHero))
                return true;

            if (gameHero != null && IsSameEntityForDamage(source, gameHero))
                return true;

            try
            {
                if ((source is Hero || source is KingSkin) && !IsKnownRemoteClientEntity(source))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static bool IsKnownRemoteClientEntity(Entity? source)
        {
            if (source == null)
                return false;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null && IsSameEntityForDamage(source, client))
                    return true;
            }

            return false;
        }

        internal static bool IsSameEntityForDamage(Entity? left, Entity? right)
        {
            if (left == null || right == null)
                return false;

            if (ReferenceEquals(left, right))
                return true;

            try
            {
                var leftUid = left.__uid;
                var rightUid = right.__uid;
                if (leftUid > 0 && rightUid > 0 && leftUid == rightUid)
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private static string BuildRuntimeQueueDetails()
        {
            lock (Sync)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"tracked={trackedMobs.Count} hostDirty={hostDirtyMobQueue.Count}/{hostDirtyFlagsBySyncId.Count} clientDirty={clientDirtyMobQueue.Count}/{clientDirtyFlagsBySyncId.Count} moves={s_moveSnapshotsScratch.Count} states={s_batchSnapshotsScratch.Count}");
            }
        }

        internal static void ApplyHpMultiplierToTrackedMobs()
        {
            if (!MobSyncActive)
                return;

            try
            {
                List<Mob> snapshot;
                lock (Sync)
                {
                    if (trackedMobs.Count == 0)
                        return;
                    snapshot = new List<Mob>(trackedMobs);
                }

                for (var i = 0; i < snapshot.Count; i++)
                {
                    try
                    {
                        BossHpScaling.ScaleForMultiplayer(snapshot[i]);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

    }
}
