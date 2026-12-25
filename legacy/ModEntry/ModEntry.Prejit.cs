// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.KingHead;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using TwinCells.Diagnostics;
using TwinCells.Network;
using MS = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

// The session edge runs on the game thread after end-init. The node is an opaque identity
// here. ReleaseSessionOwner clears it even when disposal fails. No callbacks into a session.
internal static class SessionPrejit
{
    private static readonly object Gate = new();
    private static NetNode? pending;
    private static Thread? thread;
    private static int next;
    private static volatile bool finished;

    internal static void Start(NetNode owner)
    {
        lock (Gate)
        {
            if (finished || ModEntry.ProcessExitStarted || !ReferenceEquals(owner, ModEntry._net)) return;
            pending = owner;
            if (thread != null) return;
            try
            {
                thread = new Thread(Run)
                {
                    Name = "Twin Cells pre-JIT",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
                thread.UnsafeStart();
            }
            catch (Exception e)
            {
                pending = null;
                thread = null;
                Warn("start", e);
            }
        }
    }

    private static void Run()
    {
        while (true)
        {
            NetNode owner;
            lock (Gate)
            {
                if (finished || pending == null)
                {
                    pending = null;
                    thread = null;
                    return;
                }
                owner = pending;
                pending = null;
            }

            // Never hold Gate across the JIT. A reconnect during a prepare leaves the new
            // owner pending. Only this worker advances next, including on entry failure.
            try { Prepare(owner); }
            catch (Exception e) { Warn("plan", e); }
        }
    }

    private static void Prepare(NetNode owner)
    {
        long start = Stopwatch.GetTimestamp();
        var methods = Plan.Methods;
        int prepared = 0, failed = 0;
        while (next < methods.Length && !ModEntry.ProcessExitStarted &&
               ReferenceEquals(Volatile.Read(ref ModEntry._net), owner))
        {
            var (type, name, found) = methods[next++];
            try
            {
                var method = found ?? throw new MissingMethodException(type.Name, name);
                // Only ordinary IL bodies owned by this assembly. No generic definitions,
                // constructor handles, delegates, Invoke, attribute activation or game calls.
                if (type.Assembly != typeof(SessionPrejit).Assembly || type.IsGenericType ||
                    method.IsGenericMethod || method.ContainsGenericParameters || method.IsAbstract ||
                    (method.Attributes & MethodAttributes.PinvokeImpl) != 0 || method.GetMethodBody() == null) continue;
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                prepared++;
            }
            catch (Exception e)
            {
                failed++;
                Warn(type.Name + "." + name, e);
            }
        }

        if (next == methods.Length) finished = true;
        int skipped = Plan.Detoured.Length + methods.Length - prepared - failed;
        CoopDiagLog.Info(FrameLog.Prejit(prepared, skipped, failed, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
    }

    private static void Warn(string entry, Exception error) =>
        CoopDiagLog.Warn(FrameLog.PrejitError(entry, error.GetType().Name));

    // Keep metadata resolution on the worker. Test-Prejit verifies the exact table against
    // this build and guards interop .cctors in a fresh load context. PrepareMethod only
    // compiles the original IL body. Include callees behind the instrumented entry points.
    private static class Plan
    {
        // Original bodies replaced at startup by Diag timing and part 19 SleepMotion.
        // Conservatively skip these even with either hook disabled. No Harmony queries
        // or dynamic replacement handles on the worker.
        internal static readonly (Type, string)[] Detoured =
        {
            (typeof(ModEntry), nameof(ModEntry.EnsureClientKingSlot)),
            (typeof(GhostHero), nameof(GhostHero.CreateGhostKing)),
            (typeof(GhostKing), nameof(GhostKing.init)),
            (typeof(GhostKing), nameof(GhostKing.EnsureRuntimeDependencies)),
            (typeof(GhostKing), nameof(GhostKing.initGfx)),
            (typeof(GhostKing), nameof(GhostKing.ApplyRemoteSkin)),
            (typeof(ModEntry), nameof(ModEntry.RecreateClientHead)),
            (typeof(MS), nameof(MS.FlushHostDirtyMobQueue)),
            (typeof(MS), nameof(MS.TryBuildHostMobDeltaSnapshot))
        };

        private static readonly Type AnimKey = typeof(MS).GetNestedType("AnimPayloadKey", BindingFlags.NonPublic)
            ?? throw new MissingMemberException(typeof(MS).FullName, "AnimPayloadKey");

        internal static readonly (Type, string)[] Entries =
        {
            // The first avatar enters the timing patches before the managed callees.
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.SlotPre)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.TimePre)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.SlotFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.CreateFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.CheckFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.InitFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.GfxFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.DepsFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.WeaponsFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.SkinFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.HeadFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.LabelFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.DiveFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.NotifyFinal)),
            (typeof(CoopDiagTimers), "Part"),

            (typeof(GhostKing), "IsUnsafePersistedInstance"),
            (typeof(GhostKing), "ResolveLocalHero"),
            (typeof(GhostKing), "CreateDetachedInventory"),
            (typeof(KingWeaponsManager), nameof(KingWeaponsManager.init)),
            (typeof(GhostKing), "NormalizeBodySkinId"),
            (typeof(GhostKing), "ResolveBodySkinInfo"),
            (typeof(GhostKing), nameof(GhostKing.disposeGfx)),
            (typeof(GhostKing), "ResolveAnimationTracks"),
            (typeof(GhostKing), "TryRetargetCurrentSprite"),
            (typeof(GhostKing), nameof(GhostKing.initScarf)),
            (typeof(ModEntry), nameof(ModEntry.EnsureGhostKingRenderSafe)),
            (typeof(ModEntry), "GuardSingleKingSprite"),
            (typeof(ModEntry), "EnsureSpriteAnimationGroup"),
            (typeof(Kinghead), nameof(Kinghead.init)),
            (typeof(ModEntry), "ApplyArrivalCombat"),
            (CoopDiagTimers.LiftMethodOwner(), "CineVisualBeforeApplyWeapon"),
            (CoopDiagTimers.LiftMethodOwner(), "NormalizeGuardedWeaponIdentity"),

            // Rebuild is a timing label around the replacement branch inside UpdateCore.
            (typeof(KingWeaponsManager), "UpdateCore"),
            (typeof(KingWeaponsManager), "NeedsWeaponRebuild"),
            (typeof(KingWeaponSupport), nameof(KingWeaponSupport.CreateWeaponCandidate)),
            (typeof(KingWeaponSupport), nameof(KingWeaponSupport.ActivateRemoteWeapon)),

            // DualSense can patch EnterLocalFakeDeath and ReviveLocalPlayer on hotplug.
            (typeof(DeadBase), "CreateCorpse"),
            (typeof(RemoteDownedCorpse), "CreateCorpse"),
            (typeof(ModEntry), "ConsumeReviveRequests"),
            (typeof(ModEntry), "StopLocalDeadCine"),
            (typeof(ModEntry), "RestoreLocalHeroPhysics"),
            (typeof(ModEntry), "BeginRemoteReviveVisibilityRecovery"),
            (typeof(ModEntry), "RestoreRemoteKingRenderAfterRevive"),

            (CoopDiagTimers.LiftMethodOwner(), "AllowElevatorActivation"),
            (CoopDiagTimers.LiftMethodOwner(), "BeforeElevatorPhysics"),
            (CoopDiagTimers.LiftMethodOwner(), "PumpElevators"),
            (CoopDiagTimers.LiftMethodOwner(), "PumpElevatorRide"),
            // A guest's own start of a lift, from the press through the blend.
            (CoopDiagTimers.LiftMethodOwner(), "SendElevatorAct"),
            (CoopDiagTimers.LiftMethodOwner(), "CanPredictElevator"),
            (CoopDiagTimers.LiftMethodOwner(), "GuideElevator"),
            (CoopDiagTimers.LiftMethodOwner(), "StepElevatorPrediction"),
            (CoopDiagTimers.LiftMethodOwner(), "SettleElevator"),
            (typeof(LiftPrediction), nameof(LiftPrediction.Tick)),
            (typeof(LiftPrediction), "Meet"),
            (typeof(LiftPrediction), "Blend"),

            (typeof(ModEntry), "ApplyReceivedBossCine"),
            (typeof(ModEntry), "TryTriggerBossCinematic"),
            (typeof(ModEntry), "TryCreateBossCinematicDirectly"),

            // The first host flush shares a frame with activation, registry and resync.
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.FrameCorePre)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.FrameCoreFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.ActivationFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.DirtyFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.BossScanFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.RegistryPre)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.RegistryFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.PriorityFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.PassPre)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.PassFinal)),
            (typeof(CoopDiagTimers), nameof(CoopDiagTimers.TombstoneFinal)),
            (typeof(CoopDiagTimers), "Step"),
            (CoopDiagTimers.LiftMethodOwner(), "SendSleepBoundary"),
            (CoopDiagTimers.LiftMethodOwner(), "StopSleepingVelocity"),
            (typeof(MS), "TryDequeuePendingHostDirtyMob"),
            (typeof(MS), "TryBuildHostDirtySnapshotForQueue"),
            (typeof(MS), "GetHostMobSyncPriority"),
            (typeof(MS), "BuildAnimPayload"),
            (AnimKey, "Read"),
            (AnimKey, "Pointer"),
            (typeof(MS), "BuildMobStateTypeSignature"),
            (typeof(MS), "TrySendHostStatesBatchAsync"),
            (typeof(MS), "TrySendHostMovesBatchAsync"),
            (typeof(MS), "BuildHostMobStatePayload"),
            // The host sends a framed line. Both entry points forward to the same encoder.
            (typeof(MobWireBinary), nameof(MobWireBinary.TryBuildMobStatesBinary)),
            (typeof(MobWireBinary), nameof(MobWireBinary.TryBuildMobStatesLine)),
            (typeof(MobWireBinary), "TryEncodeStates"),
            (typeof(NetNode), nameof(NetNode.TryPrepareMobMove)),
            (typeof(MobMoveBinary), nameof(MobMoveBinary.TryBuildMovesLine))
        };

        // The first strikes of a session, with their verdicts, pushes, control and kills, and the first attack of an enemy, on the PC
        // that makes them, the one that applies them and the one that shows them. Without this the first fight compiles more than 400
        // methods within its first second. Test-FirstFight finds out which. A type with "*" stands for all of its own methods, so a
        // new one joins by itself.
        private const string All = "*";
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        internal static readonly (Type Type, string Names)[] Combat =
        {
            (typeof(GuestStrikes), All),
            (typeof(HostStrikes), All),
            (typeof(CombatRecord), All),
            (typeof(CombatRules), All),
            (typeof(ReplicaDots), All),
            (typeof(StrikeTerms), All),
            (Nested(typeof(MS), "KillPending"), All),
            (Nested(typeof(MS), "PartnerHitEffects"), All),
            (Nested(typeof(MS), "ClientStrike"), All),
            (Nested(typeof(MS), "PeerHit"), All),
            (Nested(typeof(MS), "PendingMobHitApply"), All),
            (Nested(typeof(MS), "HitState"), All),
            (Nested(typeof(MS), "GuestOrder"), "Hit"),
            (Nested(typeof(MS), "DeathReceipts"), All),
            (Nested(typeof(MS), "HostEngagement"), "Forget FollowUnseen Hit Observe"),
            (Nested(Nested(typeof(MS), "HostEngagement"), "Score"), All),
            (Nested(typeof(MS), "ClientMobDraw"), All),
            (Nested(typeof(MS), "ClientMobState"), "WithHealth"),
            (typeof(MS),
                "Hook_Mob_onDamage Hook_Mob_beforeTryToPreventDeath Hook_Entity_setAffectS_MobSync SendStrike ReportStrike SettleClientLife " +
                "HoldClientHit TakeClientHits SweepClientStrikes CloseStrike AddOpenDamage ReleaseOpenDamage ClientLifeForWrite " +
                "DisplayedClientLife ApplyAuthoritativeLifeState ClientHitType RegisteredReplica RetiredClientTarget StrikeTicket FrameOf " +
                "GuestOwns HiddenByKill ClientDeathAuthorized ClearSuppressedClientBossDie TryRecoverClientSyncMobLifeAfterLocalDamage " +
                "TryRecoverSuppressedClientBossDie TryRecoverSuppressedClientMobDie OpenPush NamePush HaltPushes SettlePush OwnPushLead " +
                "RunReplicaStep StepClock get_InMobCode DropControl InstallControl RenewControl ForgetAppliedAffects TryMarkMobAffectDirty " +
                "ConsumeIncomingMobHits ApplyIncomingMobHits ApplyIncomingDamageIntent ReplayPeerHit ResolvePeerHitSource PeerSourceFor " +
                "ResolveHostPlayerCombatEntity SendVerdict SendRefusal SendVerdictRow TryApplyHostMobHitCombatRefresh SameActor " +
                "FlushGhostDespawnEchoes TryShowPartnerHit ShowPartnerHit ReserveClientHitFeedback NativeDeathCompleted GetSyncX GetSyncY " +
                "GetMobLifeOrFallback TryGetMobLifeAndMaxSafe GetMobWorldCells QuantizeWorldPositionToCells IsApproximatelyEqual " +
                "IsAuthoritativePeerAttack IsCorpseLikeCombatTargetEntity IsDamageFromLocalPlayer IsLocalPlayerDamageSource " +
                "IsSameEntityForDamage IsHardInvalidPlayerTargetEntity IsKnownPlayerEntity IsKnownRemoteHitSenderOnHost " +
                "IsPreservablePlayerCombatTargetEntity MobHitQuantizedFallbackPositionMatchesLocked MobHitQuantizedPositionCloseEnoughLocked " +
                "MobHitRegistryStillTrustworthyLocked MobHitRegistryTypeMatchesLocked " +
                "WindUp WaitForVerdict AnswerWaitingCues ReplayWaitingCues MirrorShield FollowBossLevel"),
            // MOBDIE, from the native death on the host to the one on the guest.
            (typeof(MS),
                "CompleteMobDeath PublishCompletedMobDeath CompleteRuntimeDeath CompleteHostStoryReward RuntimeDeathOwner OwnsStoryDeath " +
                "StoryFinisher SafeMobMaxLife RemoveTrackedMobLocked RemoveTrackedMobAtIndexLocked CleanupTrackedMobCachesLocked " +
                "DropHeldBirthHits LogRemoveAttemptLocked HasClientMobTombstoneLocked TryCreateClientMobTombstoneLocked " +
                "LogTombstoneCreateSkippedLocked AcceptClientDeathLocked ResolveMobFromDieLocked ApplyBoundMobDeath ReceiveStoryReward " +
                "RetireFinishedCounterpart RunWithSuppressedMobDieSend WaitForPlannedNativeDeathLocked GetClientAuthoritativeLifeFallback " +
                "RememberDepartureLocked ReadDepartureLocked"),
            (typeof(MobCounters), "RememberDeath SelectLevel TakeDeath RecordDeath"),
            (typeof(MobWireCodec), "BuildMobDieLine BuildMobEventsLine"),
            (typeof(PortableCore.MobLifecycleLedger), "MarkDead"),
            (typeof(TwinCells.Modes.SharedLoot.SharedLootRun), "Mob"),
            (Nested(typeof(TwinCells.Modes.SharedLoot.SharedLootRun), "SharedSource"), "Dispose"),
            // The first attack of an enemy, from the skill or the touch in the host's game to the copy that plays it.
            (typeof(AttackPresentation), All),
            (Nested(typeof(MS), "MobCode"), All),
            (typeof(OldSkillRun), "Advance"),
            (typeof(MS),
                "Hook_Mob_queueAttack Hook_OldMobSkill_prepareOnOwnerTarget Hook_OldMobSkill_execute Hook_MobSkill_execute " +
                "Hook_Mob_contactAttack ShouldSendHostContactPacket IsInvalidPlayerTargetEntity IsPreservablePlayerCombatTargetForMob " +
                "EnsureMobTracked FindEnsuredMobIndexLocked HasLocalQueuedOrChargingSkill ResolveMobAttackTargetEntity ResolveHostTargetUserId " +
                "TrySendHostMobAttack SingleEvent SingleUpdate NextHostBossAttackSeq NormalizeDir ReplayReceivedAttack " +
                "ProcessClientMobAttackIntent ProcessClientOldSkillQueue ProcessClientOldSkillPrepare ProcessClientOldSkillExecute " +
                "ProcessClientNewSkillExecute TryPrepareClientOldSkillOnOwnerTarget TryExecuteClientOldSkillNativeLike TryGetMobOldSkill " +
                "TrackClientOldSkill SettleClientOldSkill IsQueuedOldSkillId IsQueuedOrChargingOldSkillId ShouldBlockClientPreparation ShouldBlockAutonomousClientBossSkill " +
                "MarkClientNetworkAttackActive RegisterClientNetworkAttackExecuted WithClientNetworkAttackReplayContext " +
                "WithClientNetworkQueuedAttackContext IsClientNetworkQueuedAttackAllowed ResolveTrackedMobForIncomingAttackLocked " +
                "IsReplayedBossAttackLocked MarkBossAttackAppliedLocked DropControlledAttack ProcessClientContactAttack ClearDrawOffset " +
                "TryGetQueuedOldSkillId TryGetChargingOldSkillId TryGetChargingNewSkillId TryInvokeOldSkillChargeComplete " +
                "TrySetClientMobAttackTarget TrySetMobAttackTargetsExact TrySetNemesisTargetExact TryResolveSafeBossNemesisTarget " +
                "TryResolveClientExecuteTargetEntity TryResolveClientDirectPlayerCombatTarget ResolveClientAttackTargetEntity " +
                "TryUnlockClientMobAiAuthority MissTell ForgetMissedTell ReadyForCue TookFromQueue RefuseCue ReleaseCue Unannounced " +
                "CueIsHollow CuedSkill SkipCue"),
            // The step of an enemy on the guest's screen, which an attack moves as well.
            (typeof(MS),
                "ApplyClientReplicaVelocityHints ComputeResponsiveFacingDir GetClientInterpolationAlpha IsClientVerticalSyncEnabled " +
                "IsJumpLikeAnimPayload SetWorldXKeepingY ShouldRecoverGroundedMobFromBelowHost ToPredictionPixelsPerFrame " +
                "KnownReplica HasGravity HostWarped AimDash DropAmbush EndForTheHost KeepLocked SpinsAtHost"),
            (typeof(MobConvergence), "get_SpeedScale"),
            (typeof(MultiplayerSettingsStorage), "get_MobsInterpolationQuality get_SyncVerticalPosition"),
            (typeof(TrackedMobAliasCache), "Forget Get"),
            (typeof(MobSyncTrace),
                "LogDamageApplied LogIncomingHitApply LogRecvHits LogRecvDies LogSendMobEvents LogRecvAttacks BeforeExecute"),
            (Nested(typeof(NetNode), "HitBatch"), All),
            (Nested(typeof(NetNode), "HitEvent"), All),
            (Nested(typeof(NetNode), "MobHit"), "get_Outcome set_Outcome get_Seq set_Seq get_Terms set_Terms get_Time set_Time"),
            (typeof(NetNode),
                "AdmitStrikesLocked BufferMobHit FlushMobHits SendCombatRow SendMobEvents TryParseCombatEvent " +
                "TryParseCombatEvents TryParseMobAttackEvent TryParseMobDiePayload"),
            (Nested(CoopDiagTimers.LiftMethodOwner(), "CsfWireParsers"), All),
            (CoopDiagTimers.LiftMethodOwner(), "ValidateWirePayload"),
            (typeof(KingWeaponHooks),
                "Hook__AttackUtils_hit Hook_Entity_bump Hook_Mob_setAffectS IsAttackFromLocalHero IsAvatarItem IsRemoteItem IsSameEntity " +
                "ShouldSuppressDamageFromKingWeapon get_IsAvatarActing"),
            (typeof(KingWeaponSupport), "get_IsInKingContext"),
            (typeof(ModEntry),
                "Hook_Game_hasCinematic HasAnyPlayerDownedForCombat IsEntityDownedForCombat IsLocalPlayerDowned IsModFakeDeathCine " +
                "IsRemotePlayerDowned TryGetClientIndex get_Instance"),
            (typeof(TwinCells.Modes.SharedLoot.LootWorld), "Equals op_Equality"),
            (typeof(PerfCounters.Histogram), "Observe")
        };

        // One row for each method. A name that is gone has none and fails in Prepare, with a line in the log.
        internal static readonly (Type Type, string Name, MethodInfo? Method)[] Methods = Resolve();

        private static Type Nested(Type owner, string name) =>
            owner.GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic) ?? throw new MissingMemberException(owner.FullName, name);

        private static (Type, string, MethodInfo?)[] Resolve()
        {
            var rows = new List<(Type, string, MethodInfo?)>();
            foreach (var (type, name) in Entries) rows.Add((type, name, type.GetMethod(name, Declared)));
            foreach (var (type, names) in Combat)
                if (names == All) AddAll(type, rows);
                else
                    foreach (string name in names.Split(' '))
                    {
                        int before = rows.Count;
                        foreach (var method in type.GetMethods(Declared))
                            if (method.Name == name && Ordinary(method)) rows.Add((type, name, method));
                        if (rows.Count == before) rows.Add((type, name, null));
                    }
            return rows.ToArray();
        }

        private static void AddAll(Type type, List<(Type, string, MethodInfo?)> rows)
        {
            if (type.IsGenericType) return;
            foreach (var method in type.GetMethods(Declared))
                // What the compiler adds to a record and no strike calls.
                if (Ordinary(method) && method.Name is not ("ToString" or "PrintMembers" or "GetHashCode" or "Equals" or "Deconstruct" or
                    "op_Equality" or "op_Inequality" or "<Clone>$")) rows.Add((type, method.Name, method));
            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) AddAll(nested, rows);
        }

        private static bool Ordinary(MethodInfo method) => !method.IsAbstract && !method.ContainsGenericParameters && method.GetMethodBody() != null;
    }
}
